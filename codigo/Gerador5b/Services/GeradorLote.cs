using System.Diagnostics;
using Gerador5b.Models;

namespace Gerador5b.Services;

/// <summary>
/// Thread de trabalho que emite o lote (seção 2.3.4.4 do TR-05).
///
/// Cada ciclo manda Total pacotes, na taxa escolhida. Para cada evento ativo (no máximo um
/// por zona) há dois grupos:
///   (i)   mesma área: falhas com jitter ±Δ em torno do centro escolhido;
///   (ii)  falhas isoladas: falhas espalhadas a ±Δ_iso, que o DBSCAN deve tratar como ruído;
/// e o resto do ciclo é
///   (iii) telemetria normal (código 0) das demais unidades, cada uma na sua zona.
/// As falhas de todos os eventos são distribuídas por igual ao longo do ciclo, e não todas no começo.
///
/// Os IDs são varridos em sequência: (i) pega os primeiros IDs da zona do evento, (ii) os
/// seguintes, e (iii) percorre todas as zonas pulando esses. Como todo ciclo repete a mesma
/// sequência, cada ID mantém o mesmo codigo_evento entre ciclos e a Regra 2 não vê transições falsas.
///
/// Os eventos podem ser criados, alterados e apagados com o lote rodando (AplicarEvento e
/// ApagarEvento). A thread percebe a troca no pacote seguinte, encerra o ciclo corrente e começa
/// um novo com a composição nova, sem pausa na emissão. Apagar o evento de uma zona faz a
/// varredura mandar código 0 para as casas dela que estavam em falta, que é o restabelecimento
/// visto pelo Motor 5a; os eventos das outras zonas continuam.
/// </summary>

public sealed class GeradorLote
{
    private readonly ParametrosLote p;
    private readonly ContadoresEnvio contadores;
    private readonly object travaEventos = new();

    // Campos que a UI pode mudar com o lote rodando (taxa e "Manter evento").
    private volatile int taxa;
    private volatile bool manterEvento;

    // Eventos ativos (no máximo um por zona) e a zona por onde a varredura começa, que é a
    // última zona alterada. A UI troca o objeto inteiro (imutável); a thread de envio compara
    // a referência para saber se houve mudança.
    private sealed record Composicao(EventoLote[] Eventos, int ZonaInicial);
    private volatile Composicao composicao;

    // Progresso, lido pela UI Thread.
    private long enviadosNoCiclo;
    private int cicloAtual;

    public GeradorLote(ParametrosLote parametros, ContadoresEnvio contadores, int taxa, bool manterEvento)
    {
        p = parametros;
        this.contadores = contadores;
        Taxa = taxa;
        ManterEvento = manterEvento;
        EventoLote inicial = EventoLote.De(parametros);
        composicao = new Composicao(inicial.TemFalhas ? [inicial] : [], parametros.IndiceZona);
    }

    /// <summary>Eventos em emissão, um por zona.</summary>
    public IReadOnlyList<EventoLote> Eventos => composicao.Eventos;

    /// <summary>
    /// Chamado pela UI Thread: cria ou substitui o evento da zona do "novo" (as outras zonas
    /// não mudam). Um evento sem falhas equivale a apagar o da zona. Vale a partir do próximo pacote.
    /// </summary>
    public void AplicarEvento(EventoLote novo)
    {
        // O lock só serializa cliques da UI. A thread de envio não entra aqui: ela apenas
        // compara a referência de "composicao" a cada pacote e nunca espera por ele.
        lock (travaEventos)
        {
            var lista = composicao.Eventos.Where(e => e.IndiceZona != novo.IndiceZona).ToList();
            if (novo.TemFalhas) lista.Add(novo);
            composicao = new Composicao(lista.OrderBy(e => e.IndiceZona).ToArray(), novo.IndiceZona);
        }
    }

    /// <summary>Chamado pela UI Thread: remove o evento da zona (restabelecimento dela).</summary>
    public void ApagarEvento(int indiceZona)
    {
        lock (travaEventos)
            composicao = new Composicao(composicao.Eventos.Where(e => e.IndiceZona != indiceZona).ToArray(), indiceZona);
    }

    public int Taxa
    {
        get => taxa;
        set => taxa = Math.Clamp(value, 1, 1_000_000);
    }

    public bool ManterEvento
    {
        get => manterEvento;
        set => manterEvento = value;
    }

    public int TotalPorCiclo => p.Total;
    public long EnviadosNoCiclo => Interlocked.Read(ref enviadosNoCiclo);
    public int CicloAtual => Volatile.Read(ref cicloAtual);

    /// <summary>Mensagem do erro que derrubou a thread, se houver.</summary>
    public string? Erro { get; private set; }

    /// <summary>
    /// Sobe a thread de envio. LongRunning faz o TaskScheduler criar uma thread dedicada
    /// em vez de prender uma do pool por minutos.
    /// </summary>
    public Task Iniciar(CancellationToken token) =>
        Task.Factory.StartNew(() => Executar(token), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>Um pacote de falta do ciclo: ID, zona, centro, amplitude do jitter e código.</summary>
    private readonly record struct Falha(int Id, int IndiceZona, double Lat, double Lon, double Amplitude, int Codigo);

    // Laço da thread de envio. Cada volta do do/while é um ciclo de Total pacotes;
    // com "Manter evento" marcado, o ciclo se repete até o Parar.
    private void Executar(CancellationToken token)
    {
        try
        {
            // Socket próprio desta thread: nada é compartilhado com a oscilação nem com a UI.
            using var emissor = new EmissorUdp(p.Destino, contadores);
            var rnd = new Random();
            var ritmo = new ControleRitmo(this);
            bool eventoTrocado;

            do
            {
                // Composição do ciclo: lida dos eventos vigentes no início de cada ciclo.
                Composicao comp = composicao;
                EventoLote[] evs = comp.Eventos;
                eventoTrocado = false;

                Falha[] falhas = MontarFalhas(evs, out int[] ultimoReservado);
                int nFalhas = falhas.Length;

                Interlocked.Increment(ref cicloAtual);
                Interlocked.Exchange(ref enviadosNoCiclo, 0);

                // Começa pela zona alterada por último: ao apagar um evento, as casas dela
                // recebem o código 0 logo no início do ciclo.
                var varredura = new VarreduraIds(p.Zonas, comp.ZonaInicial, ultimoReservado, p.IdExcluido);
                int falhasEnviadas = 0;

                for (int k = 0; k < p.Total; k++)
                {
                    // Segura até a hora do próximo pacote; devolve false se o Parar foi clicado.
                    if (!ritmo.AguardarVez(token)) return;

                    if (!ReferenceEquals(comp, composicao))
                    {
                        // O operador aplicou ou apagou um evento: recomeça o ciclo já com a nova composição.
                        eventoTrocado = true;
                        break;
                    }

                    // Mesma ideia do algoritmo de Bresenham: o pacote k é falha quando a
                    // "cota" proporcional de falhas até aqui ainda não foi atingida.
                    bool ehFalha = nFalhas > 0 && (long)(k + 1) * nFalhas / p.Total > falhasEnviadas;

                    if (ehFalha)
                    {
                        Falha f = falhas[falhasEnviadas++];
                        emissor.Enviar(f.Id, p.Zonas[f.IndiceZona].Codigo, f.Codigo,
                            JitterEspacial.Aplicar(f.Lat, f.Amplitude, rnd),
                            JitterEspacial.Aplicar(f.Lon, f.Amplitude, rnd));
                    }
                    else
                    {
                        (int id, int iz) = varredura.Proximo();
                        Zona z = p.Zonas[iz];
                        // Na zona de um evento, o centro é o do evento (pode ter sido editado).
                        EventoLote? ev = Array.Find(evs, e => e.IndiceZona == iz);
                        double lat = ev?.Latitude ?? z.Lat;
                        double lon = ev?.Longitude ?? z.Lon;

                        emissor.Enviar(id, z.Codigo, (int)CodigoEvento.OperacaoNormal,
                            JitterEspacial.Aplicar(lat, p.Jitter, rnd),
                            JitterEspacial.Aplicar(lon, p.Jitter, rnd));
                    }

                    Interlocked.Increment(ref enviadosNoCiclo);
                }
            }
            while ((manterEvento || eventoTrocado) && !token.IsCancellationRequested);
        }
        catch (Exception ex)
        {
            Erro = ex.Message;
        }
    }

    /// <summary>
    /// Monta as falhas do ciclo, de todos os eventos, já na ordem de envio. Cada evento usa os
    /// primeiros IDs da faixa da sua zona (mesma área, depois isoladas), pulando o ID em teste de
    /// oscilação. Para espalhar cada grupo por igual no ciclo, o item i de um grupo com n itens
    /// recebe a posição (i + 0,5) / n, e a lista é ordenada por essa posição. O total de falhas
    /// é limitado ao tamanho do ciclo.
    /// ultimoReservado[z] é o maior ID usado como falha na zona z (IdIni - 1 se nenhum).
    /// </summary>
    private Falha[] MontarFalhas(EventoLote[] evs, out int[] ultimoReservado)
    {
        ultimoReservado = p.Zonas.Select(z => z.IdIni - 1).ToArray();
        var itens = new List<(double Pos, Falha F)>();
        int restante = p.Total;

        foreach (EventoLote ev in evs)
        {
            Zona z = p.Zonas[ev.IndiceZona];
            int desejado = Math.Min(ev.MesmaArea + ev.Isolados, restante);
            int nMesma = Math.Min(ev.MesmaArea, desejado);
            int nIso = desejado - nMesma;

            int id = z.IdIni;
            int Proximo()
            {
                while (id == p.IdExcluido) id++;
                return id <= z.IdFim ? id++ : -1;
            }

            for (int i = 0; i < nMesma; i++)
            {
                int idF = Proximo();
                if (idF < 0) break;
                itens.Add(((i + 0.5) / nMesma, new Falha(idF, ev.IndiceZona, ev.Latitude, ev.Longitude, p.Jitter, ev.CodigoFalha)));
                ultimoReservado[ev.IndiceZona] = idF;
            }
            for (int i = 0; i < nIso; i++)
            {
                int idF = Proximo();
                if (idF < 0) break;
                itens.Add(((i + 0.5) / nIso, new Falha(idF, ev.IndiceZona, ev.Latitude, ev.Longitude, p.JitterIsolado, ev.CodigoFalha)));
                ultimoReservado[ev.IndiceZona] = idF;
            }
            restante -= desejado;
        }

        return itens.OrderBy(x => x.Pos).Select(x => x.F).ToArray();
    }

    /// <summary>
    /// Segura a thread até chegar a vez do próximo pacote.
    /// Em vez de dormir entre cada pacote (33 µs a 30 mil/s, muito abaixo da resolução do
    /// Thread.Sleep), calcula quantos pacotes já deveriam ter saído desde o início e manda
    /// a diferença; quando está adiantada, dorme 1 ms. O resultado são rajadas curtas de
    /// algumas dezenas de pacotes por milissegundo, com a média exata na taxa pedida.
    /// </summary>
    private sealed class ControleRitmo
    {
        private readonly GeradorLote dono;
        private readonly Stopwatch relogio = Stopwatch.StartNew();
        private long enviadosDesdeReferencia;
        private int taxaReferencia;

        public ControleRitmo(GeradorLote dono)
        {
            this.dono = dono;
            taxaReferencia = dono.Taxa;
        }

        public bool AguardarVez(CancellationToken token)
        {
            while (true)
            {
                // Parar clicado: a thread sai sozinha, ninguém precisa matá-la.
                if (token.IsCancellationRequested) return false;

                int t = dono.Taxa;
                if (t != taxaReferencia)
                {
                    // Operador mudou a taxa no meio do lote: recomeça a contagem a partir de agora.
                    taxaReferencia = t;
                    Rebase();
                }

                // Quantos pacotes já deveriam ter saído desde a referência, e quantos faltam.
                long devidos = (long)(relogio.Elapsed.TotalSeconds * t);
                long atraso = devidos - enviadosDesdeReferencia;

                if (atraso > t / 10 + 1)
                {
                    // Ficou mais de 100 ms para trás (GC, máquina ocupada...). Não tenta
                    // compensar tudo de uma vez, senão vira uma rajada bem acima da taxa.
                    Rebase();
                    continue;
                }

                // Atrasado: libera o pacote na hora.
                if (atraso > 0)
                {
                    enviadosDesdeReferencia++;
                    return true;
                }

                // Adiantado: espera 1 ms (a menor espera que o Sleep consegue) e confere de novo.
                Thread.Sleep(1);
            }
        }

        private void Rebase()
        {
            relogio.Restart();
            enviadosDesdeReferencia = 0;
        }
    }

    /// <summary>
    /// Cursor sobre todas as faixas de ID, zona por zona, pulando os IDs reservados para
    /// as falhas e o ID em teste. Começa pela última zona alterada; assim, ao apagar um
    /// evento, as casas que estavam em falta recebem o código 0 logo no início do ciclo.
    /// Se o lote for maior que a cidade, dá a volta.
    /// </summary>
    private sealed class VarreduraIds
    {
        private readonly IReadOnlyList<Zona> zonas;
        private readonly int[] ultimoReservado;
        private readonly int? idExcluido;
        private readonly long limiteTentativas;
        private int iz;
        private int id;

        public VarreduraIds(IReadOnlyList<Zona> zonas, int zonaInicial, int[] ultimoReservado, int? idExcluido)
        {
            this.zonas = zonas;
            this.ultimoReservado = ultimoReservado;
            this.idExcluido = idExcluido;
            limiteTentativas = zonas.Sum(z => (long)z.TotalUnidades) + zonas.Count + 1;
            iz = zonaInicial;
            id = zonas[zonaInicial].IdIni - 1;
        }

        public (int id, int iz) Proximo()
        {
            // O limite só serve para não travar num caso degenerado
            // (todas as unidades reservadas para falha).
            for (long n = 0; n < limiteTentativas; n++)
            {
                id++;
                if (id > zonas[iz].IdFim)
                {
                    iz = (iz + 1) % zonas.Count;
                    id = zonas[iz].IdIni;
                }

                if (id <= ultimoReservado[iz]) continue;
                if (id == idExcluido) continue;
                return (id, iz);
            }
            return (id, iz);
        }
    }
}
