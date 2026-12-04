namespace Motor5a.Models;

/// <summary>
/// Macrozona como o Motor 5a a enxerga (Tabela 2.3.8): o código que chega em codigo_zona,
/// o nome para a tela e a faixa de id_consumidor, de onde sai U_z para o limiar dinâmico.
/// As zonas são lidas da seção "gerador" do mesmo config.json usado pelo Gerador 5b.
/// </summary>
public sealed record Zona(string Codigo, string Nome, double Lat, double Lon, int IdIni, int IdFim)
{
    /// <summary>U_z: total de unidades consumidoras cadastradas na zona.</summary>
    public int TotalUnidades => Math.Max(0, IdFim - IdIni + 1);
}
