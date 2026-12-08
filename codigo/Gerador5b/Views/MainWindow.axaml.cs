using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;   
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Gerador5b.Models;
using Gerador5b.Services;

namespace Gerador5b.Views;

/// <summary>
/// Tela principal do Gerador 5b.
///
/// Tudo aqui roda na UI Thread e nada aqui envia pacote.
/// Os botões só montam os parâmetros e disparam as tarefas de trabalho (GeradorLote e
/// ControleOscilacao); o DispatcherTimer lê os contadores atômicos a cada 200 ms e
/// atualiza a tela. Assim a IHM continua respondendo mesmo a 50 mil pacotes/s.
/// </summary>
public partial class MainWindow : Window
{
    private const double JanelaGraficoSegundos = 60;
    private const double DesvioMaximo = 0.005; // graus: distância máxima do centro do evento ao centroide da zona

    private static readonly IBrush CorNormal = new SolidColorBrush(Color.Parse("#222222"));
    private static readonly IBrush CorErro = new SolidColorBrush(Color.Parse("#B00020"));

    private ConfiguracaoGerador config;
    private readonly ObservableCollection<Zona> zonas = new();
    private readonly ContadoresEnvio contadores = new();
    private readonly ControleOscilacao oscilacao;

    private readonly DispatcherTimer timerTela;
    private readonly Stopwatch relogioTela = Stopwatch.StartNew();
    private readonly Queue<(double t, long enviados)> amostrasTaxa = new();
    private readonly List<double> graficoX = new();
    private readonly List<double> graficoY = new();

    // Lote em andamento
    private GeradorLote? gerador;
    private Task? tarefaLote;
    private CancellationTokenSource? ctsLote;

    // Injeção de oscilação em andamento
    private Task? tarefaOscilacao;
    private CancellationTokenSource? ctsOscilacao;

    private Zona? zonaSelecionada;

    public MainWindow()
    {
        InitializeComponent();

        oscilacao = new ControleOscilacao(contadores);
        cmbZona.ItemsSource = zonas;
        gridZonas.ItemsSource = zonas;

        config = ConfiguracaoGerador.Carregar(out string msg);
        AplicarConfiguracaoNaTela();
        Mensagem(msg);

        ConfigurarGrafico();

        // 200 ms: rápido o bastante para a taxa parecer "ao vivo", lento o bastante
        // para a UI Thread passar quase o tempo todo ociosa.
        timerTela = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timerTela.Tick += TimerTela_Tick;
        timerTela.Start();

        AtualizarBotoes();
    }

    // ------------------------------------------------------------------
    //  Configuração
    // ------------------------------------------------------------------

    private void AplicarConfiguracaoNaTela()
    {
        foreach (Zona z in zonas) z.PropertyChanged -= Zona_PropertyChanged;
        zonas.Clear();
        foreach (Zona z in config.Zonas)
        {
            z.PropertyChanged += Zona_PropertyChanged;
            zonas.Add(z);
        }

        txtIp.Text = config.IpMotor;
        nudPorta.Value = config.PortaMotor; 

        nudTaxa.Maximum = Math.Max(config.TaxaEstresse, config.TaxaNominal);
        nudTaxa.Value = config.TaxaNominal;

        nudTotal.Value = config.LoteTotal;
        nudMesmaArea.Value = config.LoteMesmaArea;
        nudIsolados.Value = config.LoteIsolados;
        nudJitter.Value = (decimal)config.Jitter;
        nudJitterIso.Value = (decimal)config.JitterIsolado;

        txtArquivoConfig.Text = $"Arquivo: {config.Caminho}";

        cmbZona.SelectedIndex = zonas.Count > 0 ? 0 : -1;
    }

    private void BtnSalvarConfig_Click(object? sender, RoutedEventArgs e)
    {
        config.IpMotor = txtIp.Text?.Trim() ?? config.IpMotor;
        config.PortaMotor = Inteiro(nudPorta);
        config.LoteTotal = Inteiro(nudTotal);
        config.LoteMesmaArea = Inteiro(nudMesmaArea);
        config.LoteIsolados = Inteiro(nudIsolados);
        config.Jitter = Real(nudJitter);
        config.JitterIsolado = Real(nudJitterIso);
        config.Zonas = zonas.ToList();
        // A taxa da tela não é salva de propósito: se o operador estava testando 50 mil/s,
        // isso não deve virar a taxa nominal do arquivo.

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
        config = ConfiguracaoGerador.Carregar(out string msg);
        AplicarConfiguracaoNaTela();
        Mensagem(msg);
    }

    // ------------------------------------------------------------------
    //  Seleção de zona
    // ------------------------------------------------------------------

    private void CmbZona_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        zonaSelecionada = cmbZona.SelectedItem as Zona;
        PreencherCoordenadas();
        AtualizarFaixaZona();
    }

    // Se a zona selecionada for editada na aba de configuração, a aba principal acompanha.
    private void Zona_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, zonaSelecionada)) return;
        if (e.PropertyName is nameof(Zona.Lat) or nameof(Zona.Lon)) PreencherCoordenadas();
        AtualizarFaixaZona();
    }

    private void PreencherCoordenadas()
    {
        if (zonaSelecionada is null) return;
        txtLat.Text = zonaSelecionada.Lat.ToString("0.0000##", CultureInfo.InvariantCulture);
        txtLon.Text = zonaSelecionada.Lon.ToString("0.0000##", CultureInfo.InvariantCulture);
    }

    private void AtualizarFaixaZona()
    {
        txtFaixaZona.Text = zonaSelecionada is null
            ? ""
            : $"IDs {zonaSelecionada.IdIni:N0} a {zonaSelecionada.IdFim:N0}  ·  U_z = {zonaSelecionada.TotalUnidades:N0} unidades";
    }

    // ------------------------------------------------------------------
    //  Lote
    // ------------------------------------------------------------------

//@
//
    private void BtnIniciar_Click(object? sender, RoutedEventArgs e) 
    {
        // Evita iniciar outro lote enquanto o envio atual ainda está ativo.
        if (tarefaLote is not null) return;

        // Primeiro confirma destino, zona e coordenadas informados na tela.
        if (!LerDestino(out IPEndPoint? destino)) return;
        if (zonaSelecionada is null)
        {
            Mensagem("Selecione uma macrozona.", erro: true);
            return;
        }
        if (!LerCoordenadas(out double lat, out double lon) || !ValidarCentro(zonaSelecionada, lat, lon)) return;

        // Trabalha com uma cópia das zonas para não alterar os dados originais em uso pela interface.
        var copiaZonas = zonas.Select(z => z.Clonar()).ToList();
        if (copiaZonas.Any(z => z.TotalUnidades <= 0))
        {
            Mensagem("Há zona com faixa de IDs inválida (ID final menor que o inicial).", erro: true);
            return;
        }

        // Junta os valores dos controles em uma configuração única do lote.
        var parametros = new ParametrosLote
        {
            Destino = destino,
            Zonas = copiaZonas,
            IndiceZona = zonas.IndexOf(zonaSelecionada),
            Latitude = lat,
            Longitude = lon,
            Total = Inteiro(nudTotal),
            MesmaArea = Inteiro(nudMesmaArea),
            Isolados = Inteiro(nudIsolados),
            CodigoFalha = Math.Max(0, cmbEvento.SelectedIndex),
            Jitter = Real(nudJitter),
            JitterIsolado = Real(nudJitterIso),
            IdExcluido = Inteiro(nudIdOsc)
        };

        // Token usado pelo Parar. O GeradorLote recebe só os parâmetros copiados acima
        // e roda numa thread própria; daqui em diante a UI não participa do envio.
        ctsLote = new CancellationTokenSource();
        gerador = new GeradorLote(parametros, contadores, Inteiro(nudTaxa), chkManter.IsChecked == true);
        tarefaLote = gerador.Iniciar(ctsLote.Token);

        // Reinicia o indicador visual para acompanhar o novo lote.
        barraProgresso.Maximum = parametros.Total;
        barraProgresso.Value = 0;

        int falhas = Math.Min(parametros.MesmaArea + parametros.Isolados, parametros.Total);
        AtualizarEventoAtual();
        if (falhas == 0)
        {
            Mensagem($"Lote iniciado só com telemetria normal: {parametros.Total:N0} pacotes por ciclo a {gerador.Taxa:N0} pacotes/s → {destino}");
            AtualizarBotoes();
            return;
        }
        Mensagem($"Lote iniciado: {parametros.ZonaSelecionada.Codigo}, {parametros.Total:N0} pacotes " +
                 $"({falhas:N0} com código {parametros.CodigoFalha}) a {gerador.Taxa:N0} pacotes/s → {destino}");
        AtualizarBotoes();
    }

    private void BtnParar_Click(object? sender, RoutedEventArgs e)
    {
        // Só sinaliza. Quem percebe que as tarefas acabaram é o timer,
        // assim o clique nunca fica esperando thread nenhuma.
        ctsLote?.Cancel();
        ctsOscilacao?.Cancel();
        Mensagem("Parando o envio...");
        AtualizarBotoes();
    }

    // Evento com o lote rodando: a telemetria normal continua e só a composição muda.
    // Cada zona tem o seu evento: aplicar na Norte não mexe no evento da Leste.
    private void BtnAplicarEvento_Click(object? sender, RoutedEventArgs e)
    {
        if (gerador is null) return;
        if (zonaSelecionada is null)
        {
            Mensagem("Selecione uma macrozona.", erro: true);
            return;
        }
        if (!LerCoordenadas(out double lat, out double lon) || !ValidarCentro(zonaSelecionada, lat, lon)) return;

        var novo = new EventoLote(zonas.IndexOf(zonaSelecionada), lat, lon,
            Inteiro(nudMesmaArea), Inteiro(nudIsolados), Math.Max(0, cmbEvento.SelectedIndex));
        int outras = gerador.Eventos.Where(ev => ev.IndiceZona != novo.IndiceZona).Sum(ev => ev.MesmaArea + ev.Isolados);
        if (outras + novo.MesmaArea + novo.Isolados > gerador.TotalPorCiclo)
        {
            Mensagem($"As faltas de todos os eventos ({outras + novo.MesmaArea + novo.Isolados:N0}) passam do total do ciclo " +
                     $"({gerador.TotalPorCiclo:N0}).", erro: true);
            return;
        }

        gerador.AplicarEvento(novo);
        Mensagem(novo.TemFalhas
            ? $"Evento aplicado em {zonaSelecionada.Codigo}: {novo.MesmaArea + novo.Isolados:N0} falta(s) com código {novo.CodigoFalha}; novo ciclo iniciado."
            : $"Evento de {zonaSelecionada.Codigo} apagado: a varredura manda código 0 às casas que estavam em falta.");
        AtualizarEventoAtual();
    }

    // Apaga só o evento da zona selecionada; os das outras zonas continuam.
    private void BtnApagarEvento_Click(object? sender, RoutedEventArgs e)
    {
        if (gerador is null || zonaSelecionada is null) return;
        int indice = zonas.IndexOf(zonaSelecionada);
        if (gerador.Eventos.All(ev => ev.IndiceZona != indice))
        {
            Mensagem($"{zonaSelecionada.Codigo} não tem evento em emissão.", erro: true);
            return;
        }
        gerador.ApagarEvento(indice);
        Mensagem($"Evento de {zonaSelecionada.Codigo} apagado: a varredura manda código 0 às casas que estavam em falta (restabelecimento).");
        AtualizarEventoAtual();
    }

    private void AtualizarEventoAtual()
    {
        if (gerador is null)
        {
            txtEventoAtual.Text = "Com o lote rodando, escolha a zona, ajuste os campos e clique em Aplicar evento (um evento por zona).";
            return;
        }
        IReadOnlyList<EventoLote> evs = gerador.Eventos;
        txtEventoAtual.Text = evs.Count == 0
            ? "Eventos em emissão: nenhum (só telemetria normal, código 0)."
            : "Eventos em emissão: " + string.Join("  |  ", evs.Select(ev =>
                $"{zonas[ev.IndiceZona].Codigo}: {ev.MesmaArea:N0} mesma área, {ev.Isolados:N0} isolada(s), código {ev.CodigoFalha}"));
    }

    private void NudTaxa_ValueChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (gerador is not null) gerador.Taxa = Inteiro(nudTaxa);
    }

    private void ChkManter_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (gerador is not null) gerador.ManterEvento = chkManter.IsChecked == true;
    }

    private void FinalizarLote()
    {
        bool cancelado = ctsLote?.IsCancellationRequested == true;
        string? erro = gerador?.Erro;

        if (erro is not null)
            Mensagem($"Envio interrompido por erro: {erro}", erro: true);
        else if (cancelado)
            Mensagem($"Envio parado pelo operador após {gerador?.CicloAtual ?? 0} ciclo(s).");
        else
            Mensagem("Lote concluído.");

        ctsLote?.Dispose();
        ctsLote = null;
        tarefaLote = null;
        gerador = null;
        AtualizarEventoAtual();
        AtualizarBotoes();
    }

    // ------------------------------------------------------------------
    //  Oscilação (Regra 2)
    // ------------------------------------------------------------------

    private void BtnInjetar_Click(object? sender, RoutedEventArgs e)
    {
        if (tarefaOscilacao is not null || !MontarAlvoOscilacao(out AlvoOscilacao? alvo)) return;

        int ciclos = Inteiro(nudCiclosOsc);
        ctsOscilacao = new CancellationTokenSource();
        tarefaOscilacao = oscilacao.InjetarCiclos(alvo, ciclos, Inteiro(nudIntervaloOsc), ctsOscilacao.Token);
        Mensagem($"Injetando {ciclos} ciclo(s) 1 → 0 no consumidor {alvo.IdConsumidor} ({alvo.CodigoZona}).");
        AtualizarBotoes();
    }

    private void BtnAlternar_Click(object? sender, RoutedEventArgs e)
    {
        if (tarefaOscilacao is not null || !MontarAlvoOscilacao(out AlvoOscilacao? alvo)) return;

        ctsOscilacao = new CancellationTokenSource();
        tarefaOscilacao = oscilacao.Alternar(alvo);
        AtualizarBotoes();
    }

    private bool MontarAlvoOscilacao([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AlvoOscilacao? alvo)
    {
        alvo = null;
        if (!LerDestino(out IPEndPoint? destino)) return false;

        int id = Inteiro(nudIdOsc);
        Zona? zona = zonas.FirstOrDefault(z => z.Contem(id));
        if (zona is null)
        {
            Mensagem($"O id_consumidor {id} não pertence a nenhuma macrozona.", erro: true);
            return false;
        }

        // Se for a zona selecionada, usa o centro da tela, igual à varredura do lote.
        double lat = zona.Lat, lon = zona.Lon;
        if (ReferenceEquals(zona, zonaSelecionada) &&
            (!LerCoordenadas(out lat, out lon) || !ValidarCentro(zona, lat, lon))) return false;

        alvo = new AlvoOscilacao(destino, id, zona.Codigo, lat, lon, Real(nudJitter));
        return true;
    }

    private void FinalizarOscilacao()
    {
        if (oscilacao.Erro is not null)
            Mensagem($"Falha no teste de oscilação: {oscilacao.Erro}", erro: true);

        ctsOscilacao?.Dispose();
        ctsOscilacao = null;
        tarefaOscilacao = null;
        AtualizarBotoes();
    }

    // ------------------------------------------------------------------
    //  Atualização periódica da tela (UI Thread)
    // ------------------------------------------------------------------

    // Roda a cada 200 ms na UI Thread. A tela só lê os contadores que as threads de envio
    // atualizam; nenhuma thread de envio mexe nos controles.
    private void TimerTela_Tick(object? sender, EventArgs e)
    {
        // Tempo e contador lidos juntos, um logo depois do outro.
        double agora = relogioTela.Elapsed.TotalSeconds;
        long enviados = contadores.Enviados;

        // Taxa real = pacotes enviados no último ~1 s, por diferença dos contadores.
        amostrasTaxa.Enqueue((agora, enviados));
        while (amostrasTaxa.Count > 2 && agora - amostrasTaxa.Peek().t > 1.0)
            amostrasTaxa.Dequeue();
        (double t0, long n0) = amostrasTaxa.Peek();
        double taxaReal = agora > t0 ? (enviados - n0) / (agora - t0) : 0;

        txtTotalEnviado.Text = enviados.ToString("N0");
        txtTaxaReal.Text = taxaReal.ToString("N0");
        txtDescartados.Text = contadores.Descartados.ToString("N0");

        if (gerador is not null)
        {
            long noCiclo = gerador.EnviadosNoCiclo;
            barraProgresso.Value = noCiclo;
            txtCiclo.Text = gerador.CicloAtual.ToString("N0");
            txtProgresso.Text = $"Quantidade pacotes enviados: {noCiclo:N0} / {gerador.TotalPorCiclo:N0}";
        }

        AtualizarGrafico(agora, taxaReal);

        // O fim das tarefas é percebido aqui, e não no clique do Parar (que não espera nada).
        if (tarefaLote is { IsCompleted: true }) FinalizarLote();
        if (tarefaOscilacao is { IsCompleted: true }) FinalizarOscilacao();

        AtualizarEstadoOscilacao();

        string estado = tarefaLote is not null ? "ATIVA (lote)"
                      : tarefaOscilacao is not null ? "ATIVA (oscilação)"
                      : "OCIOSA";
        txtStatus.Text = $"Enviados: {enviados:N0}   Descartados: {contadores.Descartados:N0}   Emissão: {estado}";
    }

    private void AtualizarEstadoOscilacao()
    {
        int id = oscilacao.IdAtual;
        if (id < 0) return;
        string estado = oscilacao.EstadoAtual == 1 ? "FALTA (1)" : "NORMAL (0)";
        txtEstadoOsc.Text = $"Consumidor {id}: {estado}  ·  ciclos 1 → 0 enviados: {oscilacao.CiclosEnviados}";
    }

    private void ConfigurarGrafico()
    {
        var plot = graficoTaxa.Plot;
        plot.Title("Taxa de pacotes enviados");
        plot.XLabel("Tempo (s)");
        plot.YLabel("Pacotes/s");
        graficoTaxa.Refresh();
    }

    private void AtualizarGrafico(double agora, double taxaReal)
    {
        graficoX.Add(agora);
        graficoY.Add(taxaReal);
        while (graficoX.Count > 0 && graficoX[0] < agora - JanelaGraficoSegundos)
        {
            graficoX.RemoveAt(0);
            graficoY.RemoveAt(0);
        }

        var plot = graficoTaxa.Plot;
        plot.Clear();
        if (graficoX.Count > 1)
        {
            var linha = plot.Add.Scatter(graficoX.ToArray(), graficoY.ToArray());
            linha.MarkerSize = 0;
            linha.LineWidth = 2;
        }
        plot.Axes.SetLimitsX(Math.Max(0, agora - JanelaGraficoSegundos), Math.Max(agora, 1));
        double maximo = graficoY.Count > 0 ? graficoY.Max() : 0;
        plot.Axes.SetLimitsY(0, Math.Max(1000, maximo * 1.15));
        graficoTaxa.Refresh();
    }

    // ------------------------------------------------------------------
    //  Utilitários
    // ------------------------------------------------------------------

    private void AtualizarBotoes()
    {
        bool loteAtivo = tarefaLote is not null;
        bool oscAtiva = tarefaOscilacao is not null;
        bool parando = (ctsLote?.IsCancellationRequested ?? !loteAtivo) &&
                       (ctsOscilacao?.IsCancellationRequested ?? !oscAtiva);

        btnIniciar.IsEnabled = !loteAtivo;
        btnParar.IsEnabled = (loteAtivo || oscAtiva) && !parando;

        nudTotal.IsEnabled = !loteAtivo;           // o tamanho do ciclo fica fixo durante o lote
        btnAplicarEvento.IsEnabled = loteAtivo && !parando;
        btnApagarEvento.IsEnabled = loteAtivo && !parando;
        painelRede.IsEnabled = !loteAtivo && !oscAtiva;
        painelZonas.IsEnabled = !loteAtivo;
        painelJitter.IsEnabled = !loteAtivo;
        btnRecarregarConfig.IsEnabled = !loteAtivo && !oscAtiva;

        btnInjetar.IsEnabled = !oscAtiva;
        btnAlternar.IsEnabled = !oscAtiva;
    }

    private bool LerDestino([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPEndPoint? destino)
    {
        destino = null;
        if (!IPAddress.TryParse(txtIp.Text?.Trim(), out IPAddress? ip))
        {
            Mensagem("IP de destino inválido.", erro: true);
            return false;
        }
        destino = new IPEndPoint(ip, Inteiro(nudPorta));
        return true;
    }

    private bool LerCoordenadas(out double lat, out double lon)
    {
        lon = 0;
        if (!LerNumero(txtLat.Text, out lat) || lat is < -90 or > 90)
        {
            Mensagem("Latitude inválida (graus decimais entre -90 e 90).", erro: true);
            return false;
        }
        if (!LerNumero(txtLon.Text, out lon) || lon is < -180 or > 180)
        {
            Mensagem("Longitude inválida (graus decimais entre -180 e 180).", erro: true);
            return false;
        }
        return true;
    }

    /// <summary>
    /// O centro do evento tem de estar dentro da zona escolhida: a no máximo DesvioMaximo do
    /// centroide e mais perto dele do que do centroide de qualquer outra zona. Sem isso daria
    /// para gerar falhas rotuladas "ZONA_LESTE" com coordenadas no meio de outra zona.
    /// </summary>
    private bool ValidarCentro(Zona zona, double lat, double lon)
    {
        double Dist(Zona z) => Math.Sqrt((lat - z.Lat) * (lat - z.Lat) + (lon - z.Lon) * (lon - z.Lon));
        double d = Dist(zona);
        if (d > DesvioMaximo)
        {
            Mensagem($"A coordenada está a {d:0.0000}° do centro da {zona.Codigo}; o máximo é {DesvioMaximo:0.000}° " +
                     $"(cerca de 500 m). Use uma coordenada dentro da zona.", erro: true);
            return false;
        }
        Zona? maisPerto = zonas.Where(z => !ReferenceEquals(z, zona)).MinBy(Dist);
        if (maisPerto is not null && Dist(maisPerto) < d)
        {
            Mensagem($"A coordenada está mais perto da {maisPerto.Codigo} do que da {zona.Codigo}.", erro: true);
            return false;
        }
        return true;
    }

    // Aceita tanto "-18.9186" quanto "-18,9186" (o mockup dependia da cultura do Windows).
    private static bool LerNumero(string? texto, out double valor) =>
        double.TryParse(texto?.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out valor);

    private static int Inteiro(NumericUpDown campo) => (int)(campo.Value ?? campo.Minimum);
    private static double Real(NumericUpDown campo) => (double)(campo.Value ?? campo.Minimum);

    private void Mensagem(string texto, bool erro = false)
    {
        txtMensagem.Text = texto;
        txtMensagem.Foreground = erro ? CorErro : CorNormal;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Encerramento ordenado: cancela as tarefas e espera um pouco elas soltarem os sockets.
        timerTela.Stop();
        ctsLote?.Cancel();
        ctsOscilacao?.Cancel();
        try
        {
            Task[] pendentes = new[] { tarefaLote, tarefaOscilacao }.OfType<Task>().ToArray();
            Task.WaitAll(pendentes, TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // tarefa cancelada: esperado
        }
        base.OnClosing(e);
    }
}
