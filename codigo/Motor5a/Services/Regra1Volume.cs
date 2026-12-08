using System.Diagnostics;
using Motor5a.Models;

namespace Motor5a.Services;

/// <summary>Retrato de uma zona para a tela, publicado pela thread da Regra 1.</summary>
public sealed record ResumoZona(
    string Codigo,
    string Nome,
    int Unidades,
    int NLim,
    int Recentes,
    int Volume,
    EstadoZona Estado,
    int CasasEvento,
    int MaiorCluster,
    int Vertices);

/// <summary>
/// Thread da Regra 1, agrupamento por volume/área com limiar dinâmico (REQ-5.3, estado E4a).
///
/// Para cada zona guarda os consumidores em falta (último codigo_evento recebido = 1), com a
/// última posição e o instante do último pacote de falta. Contam id_consumidor distintos, então
/// datagramas duplicados pela rede não inflam a contagem (RST-01). A falta de um consumidor só
/// termina quando chega um pacote 0 dele (a energia voltou); 2 e 3 são ignorados. O silêncio
/// não encerra a falta: o restabelecimento é sempre explícito e determinístico.
///
/// Ciclo de vida por zona (Tabela 2.3.4):
///   OPERACAO_NORMAL → faltas reportadas na janela T ≥ N_lim(z) e maior cluster do DBSCAN ≥ N_lim(z):
///                     105/1 código 1, EM_ALARME
///   EM_ALARME       → associa as novas faltas ao evento e atualiza o polígono, sem re-emitir
///   EM_ALARME       → consumidores ainda em falta &lt; N_piso (chegaram os pacotes 0):
///                     105/1 código 0 com o último polígono, OPERACAO_NORMAL
/// </summary>
public sealed class Regra1Volume
{
    private static readonly long Freq = Stopwatch.Frequency;
    private static readonly long PeriodoAvaliacao = Freq / 10;   // 100 ms
    private static readonly long IntervaloDbscan = Freq / 2;     // tentativa de abertura: no máx. 2 por s
    private static readonly long IntervaloAtualizacao = Freq;    // perímetro em alarme: 1 por s

    private readonly FilaCompartilhada fila;
    private readonly LeitorFila leitor;
    private readonly DespachanteAlarmes despachante;
    private readonly EstadoDaZona[] zonas;

    private volatile ParametrosRegra1 parametros;
    private volatile ResumoZona[] resumo;
    private long processados;
    private long proximaAvaliacao;

    public Regra1Volume(IReadOnlyList<Zona> zonas, ParametrosRegra1 parametros,
        FilaCompartilhada fila, LeitorFila leitor, DespachanteAlarmes despachante)
    {
        this.fila = fila;
        this.leitor = leitor;
        this.despachante = despachante;
        this.parametros = parametros;
        // Estado de evento criado uma única vez, no início (Tabela 2.3.4): uma nova
        // passagem por E1 (ex.: re-bind do socket) não zera as zonas.
        this.zonas = zonas.Select(z => new EstadoDaZona(z)).ToArray();
        resumo = MontarResumo();
    }

    public ParametrosRegra1 Parametros
    {
        get => parametros;
        set => parametros = value;
    }

    public ResumoZona[] Resumo => resumo;
    public long Processados => Interlocked.Read(ref processados);
    public string? Erro { get; private set; }

    public void Executar(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                int lidos = 0;
                while (lidos < 8192 && fila.TentarLer(leitor, out Telemetria t))
                {
                    Processar(in t);
                    lidos++;
                }
                if (lidos > 0) Interlocked.Add(ref processados, lidos);

                long agora = Stopwatch.GetTimestamp();
                if (agora >= proximaAvaliacao)
                {
                    proximaAvaliacao = agora + PeriodoAvaliacao;
                    Avaliar(agora);
                }

                if (lidos == 0) Thread.Sleep(1); // fila vazia: cede a CPU
            }
        }
        catch (Exception ex)
        {
            Erro = ex.Message;
        }
    }

    // Por pacote: falta (1) põe ou atualiza o consumidor na lista da zona; normal (0) tira.
    // Chave = id_consumidor, então pacotes repetidos da mesma casa contam uma vez só.
    private void Processar(in Telemetria t)
    {
        EstadoDaZona z = zonas[t.IndiceZona];
        if (t.CodigoEvento == (byte)CodigoEvento.FaltaEnergia)
            z.Janela[t.IdConsumidor] = new PontoFalha(t.Chegada, t.Latitude, t.Longitude);
        else if (t.CodigoEvento == (byte)CodigoEvento.OperacaoNormal && z.Janela.Count > 0)
            z.Janela.Remove(t.IdConsumidor);
    }

    // Chamado a cada 100 ms. Máquina de estados de cada zona:
    // OPERACAO_NORMAL -> EM_ALARME (abertura) e EM_ALARME -> OPERACAO_NORMAL (restabelecimento).
    private void Avaliar(long agora)
    {
        ParametrosRegra1 p = parametros;
        // A janela T vale só para a abertura: correlaciona faltas reportadas recentemente.
        long limite = agora - (long)(p.JanelaSegundos * Freq);

        foreach (EstadoDaZona z in zonas)
        {
            int nLim = p.NLim(z.Zona.TotalUnidades); // max(N_piso, p_limiar * U_z) = 500 por padrão

            if (z.Estado == EstadoZona.OPERACAO_NORMAL)
            {
                // Só roda o DBSCAN (caro) quando o volume já passou do limiar.
                int recentes = ContarRecentes(z, limite);
                z.Recentes = recentes;
                if (recentes < nLim || agora < z.ProximoDbscan) continue;
                z.ProximoDbscan = agora + IntervaloDbscan;

                List<(int Id, double Lat, double Lon)> cluster = MaiorCluster(z, p, limite);
                z.UltimoCluster = cluster.Count;
                if (cluster.Count < nLim) continue; // volume alto, mas espalhado: é ruído

                // Cluster confirmado: polígono = fecho convexo dos pontos do maior cluster.
                z.Poligono = FechoConvexo.Calcular(cluster.Select(c => (c.Lat, c.Lon)));
                z.IdsEvento.Clear();
                foreach (var c in cluster) z.IdsEvento.Add(c.Id);

                despachante.EmitirArea((int)CodigoEvento.FaltaEnergia, z.Zona.Codigo, z.IdsEvento.Count,
                    z.Poligono, z.IdsEvento);
                z.Estado = EstadoZona.EM_ALARME;
                z.ProximaAtualizacao = agora + IntervaloAtualizacao;
            }
            else // EM_ALARME
            {
                z.Recentes = ContarRecentes(z, limite);
                // Restabelecimento: só cai abaixo de N_piso quando as casas mandam código 0.
                // Silêncio não conta (o consumidor continua na lista).
                if (z.Janela.Count < p.NPiso)
                {
                    despachante.EmitirArea((int)CodigoEvento.OperacaoNormal, z.Zona.Codigo, z.IdsEvento.Count,
                        z.Poligono, z.IdsEvento);
                    z.Estado = EstadoZona.OPERACAO_NORMAL;
                    z.IdsEvento.Clear();
                    z.Poligono = null;
                    z.UltimoCluster = 0;
                    z.ProximoDbscan = 0;
                }
                else if (agora >= z.ProximaAtualizacao)
                {
                    // Escalada: associa as novas faltas ao evento e atualiza o perímetro em memória.
                    z.ProximaAtualizacao = agora + IntervaloAtualizacao;
                    List<(int Id, double Lat, double Lon)> cluster = MaiorCluster(z, p, long.MinValue);
                    z.UltimoCluster = cluster.Count;
                    if (cluster.Count >= p.MinPts)
                    {
                        foreach (var c in cluster) z.IdsEvento.Add(c.Id);
                        z.Poligono = FechoConvexo.Calcular(cluster.Select(c => (c.Lat, c.Lon))) ?? z.Poligono;
                    }
                }
            }
        }

        resumo = MontarResumo();
    }

    private static int ContarRecentes(EstadoDaZona z, long limite)
    {
        int n = 0;
        foreach (KeyValuePair<int, PontoFalha> par in z.Janela)
            if (par.Value.Chegada >= limite) n++;
        return n;
    }

    /// <summary>Maior cluster entre os consumidores em falta com último pacote de falta após "limite".</summary>
    private static List<(int Id, double Lat, double Lon)> MaiorCluster(EstadoDaZona z, ParametrosRegra1 p, long limite)
    {
        int n = limite == long.MinValue ? z.Janela.Count : ContarRecentes(z, limite);
        var ids = new int[n];
        var lat = new double[n];
        var lon = new double[n];
        int i = 0;
        foreach (KeyValuePair<int, PontoFalha> par in z.Janela)
        {
            if (par.Value.Chegada < limite) continue;
            ids[i] = par.Key;
            lat[i] = par.Value.Lat;
            lon[i] = par.Value.Lon;
            i++;
        }

        int[] rotulos = Dbscan.Agrupar(lat, lon, p.Eps, p.MinPts, out int nClusters);
        return Dbscan.MaiorCluster(rotulos, nClusters).Select(k => (ids[k], lat[k], lon[k])).ToList();
    }

    private ResumoZona[] MontarResumo()
    {
        ParametrosRegra1 p = parametros;
        return zonas.Select(z => new ResumoZona(
            z.Zona.Codigo, z.Zona.Nome, z.Zona.TotalUnidades, p.NLim(z.Zona.TotalUnidades),
            z.Recentes, z.Janela.Count, z.Estado, z.IdsEvento.Count, z.UltimoCluster, z.Poligono?.Count ?? 0)).ToArray();
    }

    private readonly record struct PontoFalha(long Chegada, double Lat, double Lon);

    /// <summary>Tudo aqui é acessado só pela thread da Regra 1.</summary>
    private sealed class EstadoDaZona(Zona zona)
    {
        public Zona Zona { get; } = zona;
        public Dictionary<int, PontoFalha> Janela { get; } = new();
        public int Recentes { get; set; }
        public EstadoZona Estado { get; set; } = EstadoZona.OPERACAO_NORMAL;
        public HashSet<int> IdsEvento { get; } = new();
        public List<(double Lat, double Lon)>? Poligono { get; set; }
        public int UltimoCluster { get; set; }
        public long ProximoDbscan { get; set; }
        public long ProximaAtualizacao { get; set; }
    }
}
