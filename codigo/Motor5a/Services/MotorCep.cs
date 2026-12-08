using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Motor5a.Models;

namespace Motor5a.Services;

/// <summary>Parâmetros fixados no Iniciar (os que exigem novo bind ficam travados enquanto o motor roda).</summary>
public sealed record ParametrosMotor(
    int PortaEscuta,
    int BufferRecepcao,
    int TentativasBind,
    IPEndPoint DestinoModulo3,
    IReadOnlyList<Zona> Zonas,
    ParametrosRegra1 Regra1,
    ParametrosRegra2 Regra2,
    string PastaLog);

/// <summary>
/// Motor CEP 5a: máquina de estados E1–E6 (seção 2.3.2) e as três worker threads
/// da Figura 2.3.1 (rede, Regra 1 e Regra 2), mais o despacho de alarmes (E5).
///
/// Tudo aqui roda fora da UI Thread. A tela só chama Iniciar/SolicitarParada e os setters
/// de parâmetros, e lê propriedades atômicas/voláteis no DispatcherTimer.
/// </summary>
public sealed class MotorCep
{
    private readonly ParametrosMotor p;
    private readonly CancellationTokenSource cts = new();

    private FilaCompartilhada? fila;
    private LeitorFila? leitorR1;
    private LeitorFila? leitorR2;
    private Regra1Volume? regra1;
    private Regra2Oscilacao? regra2;
    private DespachanteAlarmes? despachante;
    private Thread? threadRede;
    private Thread? threadR1;
    private Thread? threadR2;
    private Task? encerramento;

    private volatile EstadoMotor estado = EstadoMotor.Parado;
    private int tentativaAtual;
    private int bufferEfetivo;
    private long recebidos;   // datagramas válidos enfileirados
    private long rejeitados;  // datagramas fora do schema 105/0 (RST-04)

    public MotorCep(ParametrosMotor parametros) => p = parametros;

    /// <summary>Mensagens de log para a tela (E2, erros fatais, encerramento).</summary>
    public ConcurrentQueue<string> Mensagens { get; } = new();

    public EstadoMotor Estado => estado;
    public int TentativaAtual => Volatile.Read(ref tentativaAtual);
    public int TentativasMax => p.TentativasBind;
    public int PortaEscuta => p.PortaEscuta;
    public int BufferEfetivo => Volatile.Read(ref bufferEfetivo);
    public long Recebidos => Interlocked.Read(ref recebidos);
    public long Rejeitados => Interlocked.Read(ref rejeitados);
    public bool Encerrado => encerramento is { IsCompleted: true };

    public Regra1Volume? Regra1 => regra1;
    public Regra2Oscilacao? Regra2 => regra2;
    public DespachanteAlarmes? Despachante => despachante;
    public FilaCompartilhada? Fila => fila;
    public LeitorFila? LeitorR1 => leitorR1;
    public LeitorFila? LeitorR2 => leitorR2;

    // --------------------------------------------------------------
    //  E1: inicialização e alocação
    // --------------------------------------------------------------

    public void Iniciar()
    {
        if (estado != EstadoMotor.Parado) throw new InvalidOperationException("O motor já foi iniciado.");
        estado = EstadoMotor.E1_Inicializacao;

        // Fila compartilhada alocada uma vez (RST-02) e um cursor por regra.
        leitorR1 = new LeitorFila("Regra 1");
        leitorR2 = new LeitorFila("Regra 2");
        fila = new FilaCompartilhada(FilaCompartilhada.CapacidadePadrao, leitorR1, leitorR2);

        despachante = new DespachanteAlarmes(p.DestinoModulo3, p.PastaLog);
        regra1 = new Regra1Volume(p.Zonas, p.Regra1, fila, leitorR1, despachante);
        regra2 = new Regra2Oscilacao(p.Regra2, fila, leitorR2, despachante);

        CancellationToken token = cts.Token;

        // System.Threading.Thread nomeadas: aparecem em "ps -T -p <pid>" (Linux) e no
        // depurador, o que permite inspecionar a árvore de threads (REQ-5.5).
        threadR1 = new Thread(() => regra1.Executar(token)) { Name = "5a-Regra1", IsBackground = true };
        threadR2 = new Thread(() => regra2.Executar(token)) { Name = "5a-Regra2", IsBackground = true };
        threadRede = new Thread(() => LacoRede(token))
        {
            Name = "5a-Rede",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal // recepção nunca deve esperar as regras
        };

        threadR1.Start();
        threadR2.Start();
        threadRede.Start(); // o bind (E1 → E3 ou E2) é feito na própria thread de rede
    }

    // --------------------------------------------------------------
    //  Thread de rede: E1 (bind) → E2 (backoff) → E3 (recepção)
    // --------------------------------------------------------------

    // Thread 5a-Rede: só recebe, valida e publica na fila. Nenhuma regra roda aqui,
    // para a recepção nunca atrasar por causa de processamento.
    private void LacoRede(CancellationToken token)
    {
        var validador = new ValidadorTelemetria(p.Zonas);
        var buffer = new byte[65_536]; // alocado uma vez; reaproveitado em todo Receive

        // Laço externo: se o socket cair em E3, volta a E1/E2 e reabre.
        while (!token.IsCancellationRequested)
        {
            Socket? socket = AbrirSocketComTentativas(token);
            if (socket is null)
            {
                if (!token.IsCancellationRequested)
                {
                    Log($"E2 → E6: {p.TentativasBind} tentativas de bind na porta {p.PortaEscuta} esgotadas. Erro fatal.");
                    SolicitarParada();
                }
                return;
            }

            estado = EstadoMotor.E3_Execucao;
            Log($"E3: escutando a porta UDP {p.PortaEscuta} (buffer de recepção efetivo {BufferEfetivo:N0} bytes).");

            try
            {
                while (!token.IsCancellationRequested)
                {
                    int n;
                    try
                    {
                        n = socket.Receive(buffer);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock)
                    {
                        continue; // só para olhar o token de cancelamento
                    }

                    // Pacote fora do schema 105/0 só é contado (RST-04); o válido vai para a fila,
                    // que nunca bloqueia esta thread.
                    if (validador.TentarLer(buffer.AsSpan(0, n), Stopwatch.GetTimestamp(), out Telemetria t))
                    {
                        fila!.Publicar(in t);
                        Interlocked.Increment(ref recebidos);
                    }
                    else
                    {
                        Interlocked.Increment(ref rejeitados);
                    }
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (token.IsCancellationRequested) break;
                // Interface caiu / socket inválido: volta para E2 e tenta reabrir.
                Log($"E3 → E2: erro no socket ({ex.Message}). Reabrindo...");
            }
            finally
            {
                socket.Dispose();
            }
        }
    }

    private Socket? AbrirSocketComTentativas(CancellationToken token)
    {
        for (int k = 1; k <= p.TentativasBind && !token.IsCancellationRequested; k++)
        {
            Volatile.Write(ref tentativaAtual, k);
            estado = EstadoMotor.E1_Inicializacao;
            Socket? s = null;
            try
            {
                s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                {
                    ReceiveBufferSize = p.BufferRecepcao,
                    ReceiveTimeout = 250
                };
                s.Bind(new IPEndPoint(IPAddress.Any, p.PortaEscuta));
                // No Linux o kernel dobra o valor pedido e o limita a net.core.rmem_max.
                Volatile.Write(ref bufferEfetivo, s.ReceiveBufferSize);
                Volatile.Write(ref tentativaAtual, 0);
                return s;
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                s?.Dispose();
                estado = EstadoMotor.E2_ErroRede;
                int espera = Math.Min(8000, 500 << (k - 1)); // backoff: 0,5 s, 1 s, 2 s, 4 s, 8 s
                Log($"E2: falha no bind da porta {p.PortaEscuta} (tentativa {k}/{p.TentativasBind}): {ex.Message}." +
                    (k < p.TentativasBind ? $" Nova tentativa em {espera} ms." : ""));
                if (k < p.TentativasBind && token.WaitHandle.WaitOne(espera)) return null;
            }
        }
        return null;
    }

    // --------------------------------------------------------------
    //  Parâmetros alteráveis em tempo de execução (REQ-5.9)
    // --------------------------------------------------------------

    public void AtualizarRegras(ParametrosRegra1 r1, ParametrosRegra2 r2)
    {
        if (regra1 is not null) regra1.Parametros = r1;
        if (regra2 is not null) regra2.Parametros = r2;
    }

    public void AtualizarDestino(IPEndPoint destino)
    {
        if (despachante is not null) despachante.Destino = destino;
    }

    // --------------------------------------------------------------
    //  E6: encerramento seguro (graceful shutdown)
    // --------------------------------------------------------------

    /// <summary>
    /// Sinaliza a parada e devolve na hora. O Join das threads acontece numa tarefa à parte,
    /// para a UI Thread nunca ficar esperando.
    /// </summary>
    public Task SolicitarParada()
    {
        lock (cts)
        {
            if (encerramento is not null) return encerramento;
            cts.Cancel();
            encerramento = Task.Run(Encerrar);
            return encerramento;
        }
    }

    private void Encerrar()
    {
        // Uma rajada 105/x já iniciada termina sozinha: o envio das 3 cópias acontece sob o lock
        // do despachante e não olha o token, então a regra só sai do laço depois de concluí-la.
        foreach (Thread? t in new[] { threadRede, threadR1, threadR2 })
        {
            if (t is not null && t != Thread.CurrentThread && !t.Join(TimeSpan.FromSeconds(3)))
                Log($"E6: a thread {t.Name} não terminou em 3 s.");
        }

        long residuais = 0;
        if (fila is not null && leitorR1 is not null && leitorR2 is not null)
            residuais = Math.Max(fila.Pendentes(leitorR1), fila.Pendentes(leitorR2));

        despachante?.Dispose(); // libera o socket de envio
        fila = null;            // descarta o buffer residual
        estado = EstadoMotor.E6_Encerrado;
        Log($"E6: motor encerrado. {residuais:N0} pacote(s) residual(is) descartado(s) da fila.");
    }

    private void Log(string texto) =>
        Mensagens.Enqueue($"{DateTime.Now:HH:mm:ss}  {texto}");
}
