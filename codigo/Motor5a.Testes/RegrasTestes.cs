using System.Diagnostics;
using Motor5a.Models;
using Motor5a.Services;

namespace Motor5a.Testes;

/// <summary>
/// Regras 1 e 2 rodando de verdade: cada teste sobe a thread da regra, publica pacotes na
/// fila compartilhada (como a thread de rede faria) e observa os alarmes emitidos.
/// </summary>
public class RegrasTestes
{
    private static readonly TimeSpan Prazo = TimeSpan.FromSeconds(3);
    private const short Leste = 1;

    // ---------------------------------------------------------------- Regra 1

    private sealed class Regra1EmTeste : IDisposable
    {
        public readonly FilaCompartilhada Fila;
        public readonly DespachanteAlarmes Despachante;
        public readonly List<AlarmeEmitido> Alarmes = new();
        private readonly CancellationTokenSource cts = new();
        private readonly Task thread;

        public Regra1EmTeste(double janelaSegundos = 10)
        {
            var leitor = new LeitorFila("R1");
            Fila = new FilaCompartilhada(1 << 16, leitor);
            Despachante = Apoio.NovoDespachante(out _);
            var regra = new Regra1Volume(Apoio.Zonas, new ParametrosRegra1(janelaSegundos, 0.010, 20, 0.005, 5),
                Fila, leitor, Despachante);
            thread = Task.Factory.StartNew(() => regra.Executar(cts.Token), TaskCreationOptions.LongRunning);
        }

        public void Falta(int id, double lat, double lon) =>
            Fila.Publicar(new Telemetria(id, Leste, 1, lat, lon, Stopwatch.GetTimestamp()));

        public void Normal(int id) =>
            Fila.Publicar(new Telemetria(id, Leste, 0, -18.905, -48.25, Stopwatch.GetTimestamp()));

        public List<AlarmeEmitido> Esperar(Func<List<AlarmeEmitido>, bool> condicao, TimeSpan? prazo = null) =>
            Apoio.EsperarAlarmes(Despachante, Alarmes, condicao, prazo ?? Prazo);

        public void Dispose()
        {
            cts.Cancel();
            thread.Wait();
            Despachante.Dispose();
        }
    }

    /// <summary>600 casas distintas da Zona Leste em falta, na mesma área (jitter ±0,002°).</summary>
    private static void Apagao(Regra1EmTeste r, int casas = 600)
    {
        var rnd = new Random(3);
        for (int i = 0; i < casas; i++)
        {
            var (lat, lon) = Apoio.Jitter(rnd, -18.9050, -48.2500, 0.002);
            r.Falta(50001 + i, lat, lon);
        }
    }

    [Fact]
    public void Regra1_ApagaoConcentrado_AbreUmAlarme_ERestabeleceComCodigo0()
    {
        using var r = new Regra1EmTeste();

        Apagao(r);
        r.Esperar(a => a.Count >= 1);
        AlarmeEmitido abertura = Assert.Single(r.Alarmes);
        Assert.Equal("105/1", abertura.Uri);
        Assert.Equal(1, abertura.CodigoEvento);
        Assert.Equal("ZONA_LESTE", abertura.Alvo);
        Assert.True(abertura.Vertices >= 3);

        // As mesmas casas continuam mandando falta: não pode reenviar o 105/1 (inibição)
        Apagao(r);
        r.Esperar(_ => false, TimeSpan.FromSeconds(1.5));
        Assert.Single(r.Alarmes);

        // A energia volta: as casas mandam código 0
        for (int i = 0; i < 600; i++) r.Normal(50001 + i);
        r.Esperar(a => a.Count >= 2);
        Assert.Equal(2, r.Alarmes.Count);
        Assert.Equal(0, r.Alarmes[1].CodigoEvento);
        Assert.Equal("ZONA_LESTE", r.Alarmes[1].Alvo);
    }

    [Fact]
    public void Regra1_PacotesRepetidosDaMesmaCasa_NaoInflamAContagem()
    {
        using var r = new Regra1EmTeste();

        // 1.200 pacotes de falta, mas de só 400 casas (cada uma 3 vezes): abaixo de N_lim = 500
        for (int vez = 0; vez < 3; vez++) Apagao(r, casas: 400);

        r.Esperar(_ => false, TimeSpan.FromSeconds(1.5));
        Assert.Empty(r.Alarmes);
    }

    [Fact]
    public void Regra1_FaltasEspalhadasPelaZona_NaoAbremAlarme()
    {
        using var r = new Regra1EmTeste();
        var rnd = new Random(4);
        for (int i = 0; i < 600; i++)
        {
            var (lat, lon) = Apoio.Jitter(rnd, -18.9050, -48.2500, 0.1); // volume alto, mas sem área concentrada
            r.Falta(50001 + i, lat, lon);
        }

        r.Esperar(_ => false, TimeSpan.FromSeconds(1.5));
        Assert.Empty(r.Alarmes);
    }

    [Fact]
    public void Regra1_SilencioNaoRestabelece_SoOCodigo0()
    {
        using var r = new Regra1EmTeste(janelaSegundos: 1); // janela curta para o teste não demorar

        Apagao(r);
        r.Esperar(a => a.Count >= 1);
        Assert.Single(r.Alarmes);

        // Nenhum pacote por 2,5 s (mais que o dobro da janela T): o alarme continua aberto
        r.Esperar(_ => false, TimeSpan.FromSeconds(2.5));
        Assert.Single(r.Alarmes);
    }

    // ---------------------------------------------------------------- Regra 2

    /// <summary>Roda a Regra 2 sobre uma sequência de (segundo, código) de um único consumidor.</summary>
    private static List<AlarmeEmitido> Regra2(params (double Segundo, byte Codigo)[] pacotes)
    {
        var leitor = new LeitorFila("R2");
        var fila = new FilaCompartilhada(1 << 10, leitor);
        using DespachanteAlarmes d = Apoio.NovoDespachante(out _);
        var regra = new Regra2Oscilacao(new ParametrosRegra2(300, 3), fila, leitor, d);

        // O instante de chegada vem no próprio pacote, então dá para simular minutos sem esperar.
        long t0 = Stopwatch.GetTimestamp();
        foreach (var (s, c) in pacotes)
            fila.Publicar(new Telemetria(777, 0, c, -18.9, -48.27, t0 + (long)(s * Apoio.Freq)));

        using var cts = new CancellationTokenSource();
        Task thread = Task.Factory.StartNew(() => regra.Executar(cts.Token), TaskCreationOptions.LongRunning);
        var relogio = Stopwatch.StartNew();
        while (fila.Pendentes(leitor) > 0 && relogio.Elapsed < Prazo) Thread.Sleep(10);
        Thread.Sleep(50);
        cts.Cancel();
        thread.Wait();
        return d.Emitidos.ToList();
    }

    private static (double, byte)[] Ciclos(int n, double inicio, double passo)
    {
        var lista = new List<(double, byte)>();
        for (int i = 0; i < n; i++)
        {
            lista.Add((inicio + i * passo, 1));
            lista.Add((inicio + i * passo + passo / 2, 0));
        }
        return lista.ToArray();
    }

    [Fact]
    public void Regra2_TresQuedasEm5Min_GeramUmAlerta105_2()
    {
        AlarmeEmitido alerta = Assert.Single(Regra2(Ciclos(3, 0, 10)));
        Assert.Equal("105/2", alerta.Uri);
        Assert.Equal("777", alerta.Alvo);
        Assert.Equal(3, alerta.Quantidade);
    }

    [Fact]
    public void Regra2_DuasQuedas_NaoAlertam()
    {
        Assert.Empty(Regra2(Ciclos(2, 0, 10)));
    }

    [Fact]
    public void Regra2_QuedasMaisEspacadasQueAJanela_NaoAlertam()
    {
        Assert.Empty(Regra2(Ciclos(3, 0, 200))); // 1ª e 3ª queda a 400 s uma da outra (> 300 s)
    }

    [Fact]
    public void Regra2_DepoisDoAlerta_NovasQuedasNaJanelaNaoReenviam()
    {
        Assert.Single(Regra2(Ciclos(6, 0, 10))); // 6 quedas em 60 s: um alerta só (inibição)
    }

    [Fact]
    public void Regra2_FaltaContinuaECodigos2e3_NaoContamComoQueda()
    {
        Assert.Empty(Regra2((0, 1), (1, 1), (2, 1), (3, 1), (4, 2), (5, 3), (6, 2), (7, 3), (8, 0)));
    }
}
