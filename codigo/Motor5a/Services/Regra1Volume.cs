using System.Diagnostics;
using Motor5a.Models;

namespace Motor5a.Services;

/// <summary>Foto de uma zona pra mostrar na tela (a thread da Regra 1 publica).</summary>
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
/// Thread da Regra 1 (REQ-5.3, estado E4a): apagão por área com limiar dinâmico.
/// Pra cada zona guarda quem está em falta, com a última posição e a hora do último pacote
/// de falta. A chave é o id_consumidor, então pacote duplicado não conta duas vezes.
/// A casa só sai da lista quando manda código 0 (silêncio não conta, 2 e 3 são ignorados).
///
/// Estados de cada zona:
///   OPERACAO_NORMAL: se as faltas recentes (janela T) e o maior cluster passam de N_lim,
///                    manda 105/1 código 1 e vai pra EM_ALARME
///   EM_ALARME: vai juntando as faltas novas e atualizando o polígono, sem reenviar;
///              quando sobram menos de N_piso casas em falta, manda 105/1 código 0 e volta
/// </summary>
public sealed class Regra1Volume
{
    private static readonly long Freq = Stopwatch.Frequency;
    private static readonly long PeriodoAvaliacao = Freq / 10;   // 100 ms
    private static readonly long IntervaloDbscan = Freq / 2;     // no máximo 2 tentativas de abertura por segundo
    private static readonly long IntervaloAtualizacao = Freq;    // em alarme, atualiza o polígono 1x por segundo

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
        // o estado das zonas é criado uma vez só: se o socket for reaberto (E1 de novo),
        // as zonas não zeram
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

    // falta (1) põe ou atualiza a casa na lista da zona, normal (0) tira.
    // Como a chave é o id_consumidor, pacote repetido da mesma casa conta uma vez só.
    private void Processar(in Telemetria t)
    {
        EstadoDaZona z = zonas[t.IndiceZona];
        if (t.CodigoEvento == (byte)CodigoEvento.FaltaEnergia)
            z.Janela[t.IdConsumidor] = new PontoFalha(t.Chegada, t.Latitude, t.Longitude);
        else if (t.CodigoEvento == (byte)CodigoEvento.OperacaoNormal && z.Janela.Count > 0)
            z.Janela.Remove(t.IdConsumidor);
    }

    // roda a cada 100 ms: abertura (NORMAL -> EM_ALARME) e restabelecimento (EM_ALARME -> NORMAL)
    private void Avaliar(long agora)
    {
        ParametrosRegra1 p = parametros;
        // a janela T só vale pra abertura (faltas reportadas recentemente)
        long limite = agora - (long)(p.JanelaSegundos * Freq);

        foreach (EstadoDaZona z in zonas)
        {
            int nLim = p.NLim(z.Zona.TotalUnidades); // max(N_piso, p_limiar * U_z), 500 no padrão

            if (z.Estado == EstadoZona.OPERACAO_NORMAL)
            {
                // o DBSCAN é caro, então só roda depois que o volume passou do limiar
                int recentes = ContarRecentes(z, limite);
                z.Recentes = recentes;
                if (recentes < nLim || agora < z.ProximoDbscan) continue;
                z.ProximoDbscan = agora + IntervaloDbscan;

                List<(int Id, double Lat, double Lon)> cluster = MaiorCluster(z, p, limite);
                z.UltimoCluster = cluster.Count;
                if (cluster.Count < nLim) continue; // muita falta, mas espalhada: é ruído

                // cluster confirmado: o polígono é o fecho convexo do maior cluster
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
                // só restabelece quando as casas mandam código 0 e sobram menos de N_piso em falta.
                // Se pararem de mandar pacote, continuam na lista.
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
                    // escalada: junta as faltas novas ao evento e atualiza o polígono (só em memória)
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

    /// <summary>Maior cluster entre as casas em falta cujo último pacote veio depois de "limite".</summary>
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

    /// <summary>Só a thread da Regra 1 mexe aqui.</summary>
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
