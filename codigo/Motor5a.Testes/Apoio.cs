using System.Diagnostics;
using System.Net;
using Motor5a.Models;
using Motor5a.Services;

namespace Motor5a.Testes;

/// <summary>Peças comuns: zonas de teste, despachante descartável e espera com prazo.</summary>
internal static class Apoio
{
    public static readonly long Freq = Stopwatch.Frequency;

    public static readonly Zona[] Zonas =
    [
        new("ZONA_CENTRO", "Centro Urbano", -18.9186, -48.2772, 1, 50000),
        new("ZONA_LESTE", "Santa Mônica", -18.9050, -48.2500, 50001, 100000),
    ];

    /// <summary>Despachante que manda para uma porta local sem ninguém escutando e grava o log numa pasta temporária.</summary>
    public static DespachanteAlarmes NovoDespachante(out string pasta, int porta = 39999)
    {
        pasta = Path.Combine(Path.GetTempPath(), "motor5a_testes_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pasta);
        return new DespachanteAlarmes(new IPEndPoint(IPAddress.Loopback, porta), pasta);
    }

    /// <summary>Lê os alarmes emitidos até a condição ser satisfeita ou o prazo acabar.</summary>
    public static List<AlarmeEmitido> EsperarAlarmes(DespachanteAlarmes d, List<AlarmeEmitido> acumulado,
        Func<List<AlarmeEmitido>, bool> condicao, TimeSpan prazo)
    {
        var relogio = Stopwatch.StartNew();
        while (relogio.Elapsed < prazo)
        {
            while (d.Emitidos.TryDequeue(out AlarmeEmitido? a)) acumulado.Add(a);
            if (condicao(acumulado)) break;
            Thread.Sleep(20);
        }
        while (d.Emitidos.TryDequeue(out AlarmeEmitido? a)) acumulado.Add(a);
        return acumulado;
    }

    /// <summary>Pontos com jitter ±amplitude em torno de um centro (mesma regra do Gerador 5b).</summary>
    public static (double Lat, double Lon) Jitter(Random r, double lat, double lon, double amplitude) =>
        (lat + (r.NextDouble() * 2 - 1) * amplitude, lon + (r.NextDouble() * 2 - 1) * amplitude);
}
