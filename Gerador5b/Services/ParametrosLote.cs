using System.Net;
using Gerador5b.Models;

namespace Gerador5b.Services;

/// <summary>
/// Retrato dos campos da tela no momento em que o operador clica em Iniciar.
/// A thread de envio só enxerga isto, nunca os controles da IHM.
/// </summary>
public sealed record ParametrosLote
{
    public required IPEndPoint Destino { get; init; }

    /// <summary>Cópia das zonas (ver Zona.Clonar).</summary>
    public required IReadOnlyList<Zona> Zonas { get; init; }

    public required int IndiceZona { get; init; }

    /// <summary>Centro das falhas: centroide da zona ou a coordenada editada pelo operador.</summary>
    public required double Latitude { get; init; }
    public required double Longitude { get; init; }

    public required int Total { get; init; }
    public required int MesmaArea { get; init; }
    public required int Isolados { get; init; }
    public required int CodigoFalha { get; init; }

    public required double Jitter { get; init; }
    public required double JitterIsolado { get; init; }

    /// <summary>ID em teste no controle de oscilação; fica fora da varredura.</summary>
    public int? IdExcluido { get; init; }

    public Zona ZonaSelecionada => Zonas[IndiceZona];
}

/// <summary>
/// Evento de falta de uma zona que o lote está emitindo (no máximo um por zona). É imutável:
/// para mudar os eventos com o lote rodando, a UI Thread troca a lista inteira
/// (GeradorLote.AplicarEvento/ApagarEvento) e a thread de envio começa um novo ciclo.
/// </summary>
public sealed record EventoLote(
    int IndiceZona,
    double Latitude,
    double Longitude,
    int MesmaArea,
    int Isolados,
    int CodigoFalha)
{
    public bool TemFalhas => MesmaArea + Isolados > 0;

    public static EventoLote De(ParametrosLote p) =>
        new(p.IndiceZona, p.Latitude, p.Longitude, p.MesmaArea, p.Isolados, p.CodigoFalha);
}
