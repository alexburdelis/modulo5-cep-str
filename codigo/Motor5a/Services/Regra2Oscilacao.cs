using System.Diagnostics;
using Motor5a.Models;

namespace Motor5a.Services;

/// <summary>
/// Thread da Regra 2, detecção de oscilação/intermitência por consumidor (REQ-5.4, estado E4b).
///
/// Para cada id_consumidor guarda o último codigo_evento (0 ou 1) e os instantes dos ciclos
/// efetivos 1 → 0 dentro de T_osc. Só a passagem de falta (1) para normal (0) fecha um ciclo;
/// pacotes 1 repetidos de uma mesma falta contínua não contam, e os códigos 2 e 3 são ignorados.
/// Com K_quedas ciclos na janela, emite um único 105/2 e zera a lista. Os ciclos seguintes,
/// dentro de T_osc a partir do alerta, não geram novo alerta (seção 2.1.4).
/// </summary>
public sealed class Regra2Oscilacao
{
    private static readonly long Freq = Stopwatch.Frequency;
    private static readonly long PeriodoLimpeza = 30 * Freq;

    private readonly FilaCompartilhada fila;
    private readonly LeitorFila leitor;
    private readonly DespachanteAlarmes despachante;

    // Só os consumidores que já mandaram falta entram aqui; os 300 mil em operação normal
    // custam só uma busca no dicionário por pacote.
    private readonly Dictionary<int, EstadoConsumidor> consumidores = new();

    private volatile ParametrosRegra2 parametros;
    private long processados;
    private long bloqueadoAte;     // teste do REQ-5.5 (Stopwatch ticks)
    private long proximaLimpeza;
    private int emFalta;
    private int monitorados;

    public Regra2Oscilacao(ParametrosRegra2 parametros, FilaCompartilhada fila, LeitorFila leitor,
        DespachanteAlarmes despachante)
    {
        this.parametros = parametros;
        this.fila = fila;
        this.leitor = leitor;
        this.despachante = despachante;
    }

    public ParametrosRegra2 Parametros
    {
        get => parametros;
        set => parametros = value;
    }

    public long Processados => Interlocked.Read(ref processados);
    public int Monitorados => Volatile.Read(ref monitorados);
    public int EmFalta => Volatile.Read(ref emFalta);
    public bool Bloqueada => Stopwatch.GetTimestamp() < Interlocked.Read(ref bloqueadoAte);
    public string? Erro { get; private set; }

    /// <summary>
    /// Teste do REQ-5.5: suspende o processamento desta thread por um tempo, como se ela
    /// estivesse presa num cálculo longo. A rede e a Regra 1 devem seguir na mesma taxa;
    /// os pacotes ficam acumulados no cursor da Regra 2 na fila.
    /// </summary>
    public void Bloquear(TimeSpan duracao) =>
        Interlocked.Exchange(ref bloqueadoAte, Stopwatch.GetTimestamp() + (long)(duracao.TotalSeconds * Freq));

    public void Executar(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (Bloqueada)
                {
                    Thread.Sleep(20);
                    continue;
                }

                int lidos = 0;
                while (lidos < 8192 && fila.TentarLer(leitor, out Telemetria t))
                {
                    Processar(in t);
                    lidos++;
                }
                if (lidos > 0) Interlocked.Add(ref processados, lidos);

                long agora = Stopwatch.GetTimestamp();
                if (agora >= proximaLimpeza)
                {
                    proximaLimpeza = agora + PeriodoLimpeza;
                    Limpar(agora);
                }

                if (lidos == 0) Thread.Sleep(1);
            }
        }
        catch (Exception ex)
        {
            Erro = ex.Message;
        }
    }

    private void Processar(in Telemetria t)
    {
        int codigo = t.CodigoEvento;
        if (codigo > 1) return; // 2 e 3 não contam (REQ-5.4)

        if (!consumidores.TryGetValue(t.IdConsumidor, out EstadoConsumidor? c))
        {
            if (codigo == 0) return; // normal e sem histórico: nada a guardar
            c = new EstadoConsumidor();
            consumidores.Add(t.IdConsumidor, c);
            Volatile.Write(ref monitorados, consumidores.Count);
        }

        if (codigo == 1)
        {
            if (c.Ultimo != 1) Interlocked.Increment(ref emFalta);
            c.Ultimo = 1; // falta repetida não muda nada
            return;
        }

        // codigo 0: só fecha um ciclo se o último estado era falta (transição 1 -> 0)
        if (c.Ultimo != 1) return;
        c.Ultimo = 0;
        Interlocked.Decrement(ref emFalta);

        ParametrosRegra2 p = parametros;
        long janela = (long)(p.JanelaSegundos * Freq);
        long agora = t.Chegada;

        if (agora < c.InibidoAte)
            return; // já alertado nesta janela: ciclo não gera novo alerta

        // Guarda o instante do ciclo e descarta os que já saíram da janela T_osc.
        c.Ciclos.Enqueue(agora);
        while (c.Ciclos.Count > 0 && c.Ciclos.Peek() < agora - janela)
            c.Ciclos.Dequeue();

        // K_quedas ciclos dentro da janela: um único 105/2, depois zera e inibe por T_osc.
        if (c.Ciclos.Count >= p.KQuedas)
        {
            despachante.EmitirOscilacao(t.IdConsumidor, c.Ciclos.Count);
            c.Ciclos.Clear();
            c.InibidoAte = agora + janela;
        }
    }

    /// <summary>Remove consumidores normalizados, sem ciclos recentes e fora do período de inibição.</summary>
    private void Limpar(long agora)
    {
        long janela = (long)(parametros.JanelaSegundos * Freq);
        var remover = new List<int>();
        foreach (KeyValuePair<int, EstadoConsumidor> par in consumidores)
        {
            EstadoConsumidor c = par.Value;
            while (c.Ciclos.Count > 0 && c.Ciclos.Peek() < agora - janela) c.Ciclos.Dequeue();
            if (c.Ultimo == 0 && c.Ciclos.Count == 0 && agora >= c.InibidoAte) remover.Add(par.Key);
        }
        foreach (int id in remover) consumidores.Remove(id);
        Volatile.Write(ref monitorados, consumidores.Count);
    }

    private sealed class EstadoConsumidor
    {
        public int Ultimo;
        public readonly Queue<long> Ciclos = new();
        public long InibidoAte;
    }
}
