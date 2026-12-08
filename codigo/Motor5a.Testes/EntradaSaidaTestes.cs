using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Motor5a.Models;
using Motor5a.Services;

namespace Motor5a.Testes;

/// <summary>Validação do 105/0, fila compartilhada e despacho dos alarmes.</summary>
public class EntradaSaidaTestes
{
    private static bool Ler(string json, out Telemetria t) =>
        new ValidadorTelemetria(Apoio.Zonas).TentarLer(Encoding.UTF8.GetBytes(json), Stopwatch.GetTimestamp(), out t);

    private const string Valido =
        "{\"URI\":\"105/0\",\"id_consumidor\":50123,\"codigo_zona\":\"ZONA_LESTE\",\"codigo_evento\":1," +
        "\"latitude\":-18.905,\"longitude\":-48.25,\"timestamp\":\"2026-12-06T12:00:00Z\"}";

    [Fact]
    public void Validador_AceitaPacoteDaTabela311()
    {
        Assert.True(Ler(Valido, out Telemetria t));
        Assert.Equal(50123, t.IdConsumidor);
        Assert.Equal(1, t.IndiceZona); // ZONA_LESTE é a segunda zona da lista
        Assert.Equal(1, t.CodigoEvento);
    }

    [Theory]
    [InlineData("\"URI\":\"105/0\"", "\"URI\":\"105/1\"")]                 // URI errada
    [InlineData("\"ZONA_LESTE\"", "\"ZONA_INEXISTENTE\"")]                 // zona desconhecida
    [InlineData("\"codigo_evento\":1", "\"codigo_evento\":7")]             // código fora de 0..3
    [InlineData("\"latitude\":-18.905,", "")]                              // campo faltando
    [InlineData("\"latitude\":-18.905", "\"latitude\":-118.905")]          // coordenada inválida
    [InlineData("}", "")]                                                  // JSON quebrado
    public void Validador_RejeitaPacoteForaDoSchema(string trecho, string troca)
    {
        Assert.False(Ler(Valido.Replace(trecho, troca), out _));
    }

    [Fact]
    public void Fila_LeitorAtrasadoNaoBloqueiaARede_PerdeOsMaisAntigos()
    {
        var lento = new LeitorFila("R2");
        var fila = new FilaCompartilhada(8, lento);

        for (int i = 1; i <= 20; i++) // 20 publicações sem nenhuma leitura: não pode travar
            fila.Publicar(new Telemetria(i, 0, 0, 0, 0, 0));

        Assert.Equal(12, lento.Descartados);
        var lidos = new List<int>();
        while (fila.TentarLer(lento, out Telemetria t)) lidos.Add(t.IdConsumidor);
        Assert.Equal(Enumerable.Range(13, 8), lidos); // ficam os 8 mais recentes, em ordem
    }

    [Fact]
    public void Despachante_EnviaRajadaDe3DatagramasIdenticos()
    {
        using var receptor = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        receptor.Client.ReceiveTimeout = 2000;
        int porta = ((IPEndPoint)receptor.Client.LocalEndPoint!).Port;
        using DespachanteAlarmes d = Apoio.NovoDespachante(out _, porta);

        d.EmitirArea(1, "ZONA_LESTE", 600, [(-18.90, -48.25), (-18.91, -48.25), (-18.90, -48.26)], [1, 2, 3]);

        IPEndPoint? origem = null;
        var copias = Enumerable.Range(0, 3).Select(_ => receptor.Receive(ref origem)).ToList();
        Assert.All(copias, c => Assert.Equal(copias[0], c));

        using JsonDocument json = JsonDocument.Parse(copias[0]);
        Assert.Equal("105/1", json.RootElement.GetProperty("URI").GetString());
        Assert.Equal(3, json.RootElement.GetProperty("poligono").GetArrayLength());
    }

    [Fact]
    public void Despachante_IdAlarmeContinuaAposReiniciarOMotor()
    {
        int primeiro;
        string pasta;
        using (DespachanteAlarmes d = Apoio.NovoDespachante(out pasta))
            primeiro = d.EmitirOscilacao(123, 3).IdAlarme;

        // "Reinicia" o motor: novo despachante, mesma pasta de log
        using var depois = new DespachanteAlarmes(new IPEndPoint(IPAddress.Loopback, 39999), pasta);
        Assert.Equal(primeiro + 1, depois.EmitirOscilacao(123, 3).IdAlarme);
    }
}
