using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Motor5a.Models;
using Motor5a.Services;

namespace Motor5a.Views;

/// <summary>
/// Tela principal do Motor CEP 5a.
///
/// Igual ao Gerador 5b: tudo aqui roda na UI Thread e nada aqui recebe pacote nem executa
/// regra. Os botões só criam/param o MotorCep e trocam parâmetros (objetos imutáveis trocados
/// por referência). O DispatcherTimer lê os contadores a cada 200 ms e atualiza a tela.
/// </summary>
public partial class MainWindow : Window
{
    private const double JanelaGraficoSegundos = 60;
    private const int MaxAlarmesNaTela = 500;
    private const int MaxLinhasLog = 400;

    private static readonly IBrush CorNormal = new SolidColorBrush(Color.Parse("#222222"));
    private static readonly IBrush CorErro = new SolidColorBrush(Color.Parse("#B00020"));
    private static readonly IBrush CorAtivo = new SolidColorBrush(Color.Parse("#1B7F3B"));

    private ConfiguracaoMotor config;
    private MotorCep? motor;

    private readonly ObservableCollection<LinhaZona> linhasZona = new();
    private readonly ObservableCollection<AlarmeEmitido> alarmes = new();
    private readonly List<string> linhasLog = new();
    private int totalAlarmes;
    private bool parandoMotor;

    private readonly DispatcherTimer timerTela;
    private readonly Stopwatch relogioTela = Stopwatch.StartNew();
    private readonly Queue<(double t, long rede, long r1, long r2)> amostras = new();
    private readonly List<double> gX = new(), gRede = new(), gR1 = new(), gR2 = new();
    private double proximaLeituraPerda;
    private long? perdaInicial;

    public MainWindow()
    {
        InitializeComponent();

        gridZonas.ItemsSource = linhasZona;
        gridAlarmes.ItemsSource = alarmes;

        config = ConfiguracaoMotor.Carregar(out string msg);
        AplicarConfiguracaoNaTela();
        Mensagem(msg);
        Log(msg);

        ConfigurarGrafico();

        timerTela = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timerTela.Tick += TimerTela_Tick;
        timerTela.Start();

        AtualizarBotoes();
    }

    // ------------------------------------------------------------------
    //  Configuração
    // ------------------------------------------------------------------

    private bool aplicandoConfig;

    private void AplicarConfiguracaoNaTela()
    {
        aplicandoConfig = true;
        nudPortaEscuta.Value = config.PortaEscuta;
        nudBuffer.Value = config.BufferRecepcao;
        nudTentativas.Value = config.TentativasBind;
        txtIpM3.Text = config.IpModulo3;
        nudPortaM3.Value = config.PortaModulo3;

        nudT.Value = (decimal)config.T;
        nudPLimiar.Value = (decimal)(config.PLimiar * 100);
        nudNPiso.Value = config.NPiso;
        nudEps.Value = (decimal)config.Eps;
        nudMinPts.Value = config.MinPts;
        nudTOsc.Value = (decimal)config.TOsc;
        nudKQuedas.Value = config.KQuedas;
        aplicandoConfig = false;

        txtArquivoConfig.Text = $"Arquivo: {config.Caminho}";

        // Antes de iniciar, a tabela mostra as zonas do arquivo com o N_lim da tela.
        if (motor is null) MostrarZonasParadas();
    }

    private void LerTelaParaConfig()
    {
        config.PortaEscuta = Inteiro(nudPortaEscuta);
        config.BufferRecepcao = Inteiro(nudBuffer);
        config.TentativasBind = Inteiro(nudTentativas);
        config.IpModulo3 = txtIpM3.Text?.Trim() ?? config.IpModulo3;
        config.PortaModulo3 = Inteiro(nudPortaM3);
        ParametrosRegra1 r1 = LerRegra1();
        ParametrosRegra2 r2 = LerRegra2();
        config.T = r1.JanelaSegundos;
        config.PLimiar = r1.PLimiar;
        config.NPiso = r1.NPiso;
        config.Eps = r1.Eps;
        config.MinPts = r1.MinPts;
        config.TOsc = r2.JanelaSegundos;
        config.KQuedas = r2.KQuedas;
    }

    private void BtnSalvarConfig_Click(object? sender, RoutedEventArgs e)
    {
        LerTelaParaConfig();
        try
        {
            config.Salvar();
            txtArquivoConfig.Text = $"Arquivo: {config.Caminho}";
            Mensagem($"Configuração salva em {config.Caminho}");
        }
        catch (Exception ex)
        {
            Mensagem($"Não foi possível salvar o config.json: {ex.Message}", erro: true);
        }
    }

    private void BtnRecarregarConfig_Click(object? sender, RoutedEventArgs e)
    {
        config = ConfiguracaoMotor.Carregar(out string msg);
        AplicarConfiguracaoNaTela();
        if (motor is not null) motor.AtualizarRegras(LerRegra1(), LerRegra2());
        Mensagem(msg);
        Log(msg);
    }

    private ParametrosRegra1 LerRegra1() => new(
        Real(nudT), Real(nudPLimiar) / 100.0, Inteiro(nudNPiso), Real(nudEps), Inteiro(nudMinPts));

    private ParametrosRegra2 LerRegra2() => new(Real(nudTOsc), Inteiro(nudKQuedas));

    private void Limiar_ValueChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (aplicandoConfig || !IsInitialized || config is null) return; // disparado durante o InitializeComponent
        if (motor is not null)
        {
            motor.AtualizarRegras(LerRegra1(), LerRegra2());
            Mensagem("Limiares atualizados no motor em execução.");
        }
        else
        {
            MostrarZonasParadas();
        }
    }

    // ------------------------------------------------------------------
    //  Iniciar / Parar
    // ------------------------------------------------------------------

    private void BtnIniciar_Click(object? sender, RoutedEventArgs e)
    {
        if (motor is not null) return;
        if (!LerDestino(out IPEndPoint? destino)) return;

        LerTelaParaConfig();
        string pastaLog = Path.Combine(Path.GetDirectoryName(config.Caminho) ?? Directory.GetCurrentDirectory(), "logs");

        var parametros = new ParametrosMotor(
            config.PortaEscuta, config.BufferRecepcao, config.TentativasBind, destino,
            config.Zonas.ToList(), LerRegra1(), LerRegra2(), pastaLog);

        motor = new MotorCep(parametros);
        perdaInicial = PerdaSocket.Ler(config.PortaEscuta) ?? 0; // contador do kernel antes deste bind
        amostras.Clear();
        motor.Iniciar();

        linhasZona.Clear();
        Mensagem($"Motor iniciado: escuta {parametros.PortaEscuta}, alarmes para {destino}. Log em {pastaLog}");
        AtualizarBotoes();
    }

    private void BtnParar_Click(object? sender, RoutedEventArgs e)
    {
        // Só sinaliza (E6). O Join das threads roda fora da UI Thread; o timer percebe o fim.
        motor?.SolicitarParada();
        parandoMotor = motor is not null;
        Mensagem("Encerrando o motor...");
        AtualizarBotoes();
    }

    private void BtnAplicarDestino_Click(object? sender, RoutedEventArgs e)
    {
        if (!LerDestino(out IPEndPoint? destino)) return;
        config.IpModulo3 = destino.Address.ToString();
        config.PortaModulo3 = destino.Port;
        motor?.AtualizarDestino(destino);
        Mensagem(motor is null
            ? $"Destino definido: {destino} (vale ao iniciar o motor)."
            : $"Destino dos alarmes alterado para {destino}.");
        Log($"Destino dos alarmes: {destino}");
    }

    private void BtnBloquear_Click(object? sender, RoutedEventArgs e)
    {
        if (motor?.Regra2 is null) return;
        int s = Inteiro(nudBloqueio);
        motor.Regra2.Bloquear(TimeSpan.FromSeconds(s));
        Mensagem($"Thread da Regra 2 bloqueada por {s} s (REQ-5.5).");
        Log($"Teste REQ-5.5: Regra 2 bloqueada por {s} s.");
    }

    private void FinalizarMotor()
    {
        Mensagem("Motor encerrado (E6).");
        motor = null;
        parandoMotor = false;
        MostrarZonasParadas();
        AtualizarBotoes();
    }

    // ------------------------------------------------------------------
    //  Atualização periódica da tela (UI Thread)
    // ------------------------------------------------------------------

    // A cada 200 ms, na UI Thread: esvazia as filas de log e de alarmes e depois lê os
    // contadores das threads para calcular as taxas e desenhar o gráfico.
    private void TimerTela_Tick(object? sender, EventArgs e)
    {
        MotorCep? m = motor;

        while (m is not null && m.Mensagens.TryDequeue(out string? linha)) Log(linha);
        if (m?.Despachante is { } desp)
        {
            // No máximo 200 alarmes por tick: uma rajada de 105/2 não congela a tela.
            for (int n = 0; n < 200 && desp.Emitidos.TryDequeue(out AlarmeEmitido? a); n++)
            {
                alarmes.Insert(0, a);
                totalAlarmes++;
                if (alarmes.Count > MaxAlarmesNaTela) alarmes.RemoveAt(alarmes.Count - 1);
                Log($"Alarme #{a.IdAlarme} {a.Uri} → {a.Destino} ({a.CopiasEnviadas} cópias): {a.Descricao}");
            }
            txtResumoAlarmes.Text =
                $"{totalAlarmes} alarme(s) nesta sessão · último id_alarme {desp.UltimoId} · " +
                $"falhas de envio {desp.FalhasEnvio} · log com os IDs em {desp.ArquivoLog}";
        }

        // O instante é lido junto com os contadores: se o trabalho acima demorar,
        // a taxa continua sendo (diferença dos contadores) / (tempo real entre as leituras).
        double agora = relogioTela.Elapsed.TotalSeconds;
        long rede = m?.Recebidos ?? 0;
        long r1 = m?.Regra1?.Processados ?? 0;
        long r2 = m?.Regra2?.Processados ?? 0;

        // Taxas = diferença dos contadores no último ~1 s.
        amostras.Enqueue((agora, rede, r1, r2));
        while (amostras.Count > 2 && agora - amostras.Peek().t > 1.0) amostras.Dequeue();
        var a0 = amostras.Peek();
        double dt = agora - a0.t;
        double taxaRede = dt > 0 ? (rede - a0.rede) / dt : 0;
        double taxaR1 = dt > 0 ? (r1 - a0.r1) / dt : 0;
        double taxaR2 = dt > 0 ? (r2 - a0.r2) / dt : 0;

        txtRecebidos.Text = rede.ToString("N0");
        txtRejeitados.Text = (m?.Rejeitados ?? 0).ToString("N0");
        txtTaxaRede.Text = taxaRede.ToString("N0");
        txtTaxaR1.Text = taxaR1.ToString("N0");
        txtTaxaR2.Text = m?.Regra2?.Bloqueada == true ? "BLOQUEADA" : taxaR2.ToString("N0");

        FilaCompartilhada? fila = m?.Fila;
        if (fila is not null && m!.LeitorR1 is { } l1 && m.LeitorR2 is { } l2)
        {
            txtPendentes.Text = $"{fila.Pendentes(l1):N0} / {fila.Pendentes(l2):N0}";
            txtDescartesFila.Text = $"{l1.Descartados:N0} / {l2.Descartados:N0}";
        }

        if (m is not null && agora >= proximaLeituraPerda)
        {
            proximaLeituraPerda = agora + 1.0;
            long? perda = PerdaSocket.Ler(m.PortaEscuta);
            txtPerdaSocket.Text = perda is null ? "n/d" : FormatarPerda(perda.Value - (perdaInicial ?? 0), rede);
        }

        if (m?.Regra1?.Resumo is { } resumo) AtualizarZonas(resumo);

        AtualizarGrafico(agora, taxaRede, taxaR1, taxaR2);
        AtualizarEstado(m);

        if (m is { Encerrado: true }) FinalizarMotor();
    }

    private static string FormatarPerda(long perdidos, long recebidos)
    {
        perdidos = Math.Max(0, perdidos);
        double pct = perdidos + recebidos > 0 ? 100.0 * perdidos / (perdidos + recebidos) : 0;
        return $"{perdidos:N0} ({pct:0.###}%)";
    }

    private void AtualizarEstado(MotorCep? m)
    {
        string texto = m?.Estado switch
        {
            null or EstadoMotor.Parado => "Estado: parado",
            EstadoMotor.E1_Inicializacao => "Estado: E1 - inicialização (bind do socket)",
            EstadoMotor.E2_ErroRede => $"Estado: E2 - erro de rede, tentativa {m.TentativaAtual}/{m.TentativasMax}",
            EstadoMotor.E3_Execucao => "Estado: E3/E4a/E4b - em execução",
            EstadoMotor.E6_Encerrado => "Estado: E6 - encerrado",
            _ => ""
        };
        txtEstadoMotor.Text = texto;
        txtEstadoMotor.Foreground = m?.Estado switch
        {
            EstadoMotor.E3_Execucao => CorAtivo,
            EstadoMotor.E2_ErroRede => CorErro,
            _ => CorNormal
        };
        txtBufferEfetivo.Text = m is { BufferEfetivo: > 0 }
            ? $"Buffer de recepção efetivo: {m.BufferEfetivo:N0} bytes (Linux: limitado por net.core.rmem_max)"
            : "";

        string erroRegra = m?.Regra1?.Erro is { } e1 ? $"  Regra 1 caiu: {e1}"
                         : m?.Regra2?.Erro is { } e2 ? $"  Regra 2 caiu: {e2}" : "";
        if (erroRegra.Length > 0) Mensagem(erroRegra.Trim(), erro: true);

        int emAlarme = linhasZona.Count(z => z.Estado == nameof(EstadoZona.EM_ALARME));
        txtStatus.Text = $"Recebidos: {m?.Recebidos ?? 0:N0}   Zonas em alarme: {emAlarme}   " +
                         $"Alarmes: {totalAlarmes}   Motor: {(m is null ? "PARADO" : m.Estado.ToString()[..2])}";
    }

    private void AtualizarZonas(ResumoZona[] resumo)
    {
        if (linhasZona.Count != resumo.Length)
        {
            linhasZona.Clear();
            foreach (ResumoZona r in resumo) linhasZona.Add(new LinhaZona());
        }
        for (int i = 0; i < resumo.Length; i++) linhasZona[i].Atualizar(resumo[i]);
    }

    private void MostrarZonasParadas()
    {
        ParametrosRegra1 p = LerRegra1();
        AtualizarZonas(config.Zonas.Select(z => new ResumoZona(z.Codigo, z.Nome, z.TotalUnidades,
            p.NLim(z.TotalUnidades), 0, 0, EstadoZona.OPERACAO_NORMAL, 0, 0, 0)).ToArray());
    }

    private void GridAlarmes_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        txtJsonAlarme.Text = gridAlarmes.SelectedItem is AlarmeEmitido a ? a.Json : "";
    }

    // ------------------------------------------------------------------
    //  Gráfico
    // ------------------------------------------------------------------

    private void ConfigurarGrafico()
    {
        var plot = graficoTaxa.Plot;
        plot.Title("Pacotes por segundo: rede e regras");
        plot.XLabel("Tempo (s)");
        plot.YLabel("Pacotes/s");
        graficoTaxa.Refresh();
    }

    private void AtualizarGrafico(double agora, double rede, double r1, double r2)
    {
        gX.Add(agora);
        gRede.Add(rede);
        gR1.Add(r1);
        gR2.Add(r2);
        int remover = 0;
        while (remover < gX.Count && gX[remover] < agora - JanelaGraficoSegundos) remover++;
        if (remover > 0)
        {
            gX.RemoveRange(0, remover);
            gRede.RemoveRange(0, remover);
            gR1.RemoveRange(0, remover);
            gR2.RemoveRange(0, remover);
        }

        var plot = graficoTaxa.Plot;
        plot.Clear();
        if (gX.Count > 1)
        {
            double[] x = gX.ToArray();
            // As três taxas costumam ser praticamente iguais e as linhas se sobrepõem.
            // Por isso cada uma tem uma espessura: a mais larga embaixo, a mais fina por cima.
            Linha(x, gRede, "Rede (recepção)", 9f, "#93C5FD");
            Linha(x, gR1, "Regra 1", 4.5f, "#F59E0B");
            Linha(x, gR2, "Regra 2", 1.8f, "#166534");
            plot.ShowLegend(ScottPlot.Alignment.UpperLeft);
        }
        plot.Axes.SetLimitsX(Math.Max(0, agora - JanelaGraficoSegundos), Math.Max(agora, 1));
        double maximo = Math.Max(gRede.Count > 0 ? gRede.Max() : 0, Math.Max(gR1.Count > 0 ? gR1.Max() : 0, gR2.Count > 0 ? gR2.Max() : 0));
        plot.Axes.SetLimitsY(0, Math.Max(1000, maximo * 1.15));
        graficoTaxa.Refresh();

        void Linha(double[] x, List<double> y, string nome, float largura, string cor)
        {
            var s = plot.Add.Scatter(x, y.ToArray());
            s.MarkerSize = 0;
            s.LineWidth = largura;
            s.Color = ScottPlot.Color.FromHex(cor);
            s.LegendText = nome;
        }
    }

    // ------------------------------------------------------------------
    //  Utilitários
    // ------------------------------------------------------------------

    private void AtualizarBotoes()
    {
        bool ativo = motor is not null;
        btnIniciar.IsEnabled = !ativo;
        btnParar.IsEnabled = ativo && !parandoMotor;
        painelRecepcao.IsEnabled = !ativo;
        btnBloquear.IsEnabled = ativo;
        btnRecarregarConfig.IsEnabled = true;
    }

    private bool LerDestino([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPEndPoint? destino)
    {
        destino = null;
        if (!IPAddress.TryParse(txtIpM3.Text?.Trim(), out IPAddress? ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            Mensagem("IP do Módulo 3 inválido (use IPv4, ex.: 192.168.0.30).", erro: true);
            return false;
        }
        destino = new IPEndPoint(ip, Inteiro(nudPortaM3));
        return true;
    }

    private static int Inteiro(NumericUpDown campo) => (int)(campo.Value ?? campo.Minimum);
    private static double Real(NumericUpDown campo) => (double)(campo.Value ?? campo.Minimum);

    private void Mensagem(string texto, bool erro = false)
    {
        txtMensagem.Text = texto;
        txtMensagem.Foreground = erro ? CorErro : CorNormal;
    }

    private void Log(string linha)
    {
        linhasLog.Add(linha);
        if (linhasLog.Count > MaxLinhasLog) linhasLog.RemoveRange(0, linhasLog.Count - MaxLinhasLog);
        txtLog.Text = string.Join(Environment.NewLine, linhasLog);
        txtLog.CaretIndex = txtLog.Text.Length;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // E6 disparado pelo fechamento da IHM: cancela as threads e espera o Join terminar.
        timerTela.Stop();
        try
        {
            motor?.SolicitarParada().Wait(TimeSpan.FromSeconds(4));
        }
        catch (AggregateException) { }
        base.OnClosing(e);
    }

    /// <summary>Linha da tabela de zonas (atualizada no lugar para a grade não piscar).</summary>
    private sealed class LinhaZona : INotifyPropertyChanged
    {
        public string Codigo { get; private set; } = "";
        public string Nome { get; private set; } = "";
        public int Unidades { get; private set; }
        public int NLim { get; private set; }
        public int Recentes { get; private set; }
        public int Volume { get; private set; }
        public int MaiorCluster { get; private set; }
        public string Estado { get; private set; } = "";
        public int CasasEvento { get; private set; }

        public void Atualizar(ResumoZona r)
        {
            Set(Codigo, r.Codigo, v => Codigo = v);
            Set(Nome, r.Nome, v => Nome = v);
            Set(Unidades, r.Unidades, v => Unidades = v);
            Set(NLim, r.NLim, v => NLim = v);
            Set(Recentes, r.Recentes, v => Recentes = v);
            Set(Volume, r.Volume, v => Volume = v);
            Set(MaiorCluster, r.MaiorCluster, v => MaiorCluster = v);
            Set(Estado, r.Estado.ToString(), v => Estado = v);
            Set(CasasEvento, r.CasasEvento, v => CasasEvento = v);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Set<T>(T atual, T novo, Action<T> atribuir, [CallerArgumentExpression(nameof(atual))] string nome = "")
        {
            if (EqualityComparer<T>.Default.Equals(atual, novo)) return;
            atribuir(novo);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nome));
        }
    }
}
