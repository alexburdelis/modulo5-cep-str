namespace Motor5a.Models;

/// <summary>
/// Zona do jeito que o motor usa: código, nome e faixa de id_consumidor (daí sai o U_z).
/// Vem da parte do gerador no mesmo config.json do 5b.
/// </summary>
public sealed record Zona(string Codigo, string Nome, double Lat, double Lon, int IdIni, int IdFim)
{
    /// <summary>U_z: total de unidades da zona.</summary>
    public int TotalUnidades => Math.Max(0, IdFim - IdIni + 1);
}
