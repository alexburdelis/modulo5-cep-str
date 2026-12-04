namespace Motor5a.Services;

/// <summary>
/// Fecho convexo pelo algoritmo de Andrew (monotone chain), O(n log n).
/// Gera a matriz poligono do alarme 105/1 (Tabela 3.2.1): vértices [latitude, longitude]
/// em ordem, sem repetir o primeiro no final e com no mínimo 3 vértices.
/// </summary>
public static class FechoConvexo
{
    /// <summary>Devolve os vértices do fecho, ou null se os pontos forem colineares (menos de 3 vértices).</summary>
    public static List<(double Lat, double Lon)>? Calcular(IEnumerable<(double Lat, double Lon)> pontos)
    {
        var p = pontos.Distinct().ToList();
        if (p.Count < 3) return null;
        p.Sort((a, b) => a.Lat != b.Lat ? a.Lat.CompareTo(b.Lat) : a.Lon.CompareTo(b.Lon));

        var fecho = new (double Lat, double Lon)[2 * p.Count];
        int k = 0;

        // Cadeia inferior
        for (int i = 0; i < p.Count; i++)
        {
            while (k >= 2 && Cruz(fecho[k - 2], fecho[k - 1], p[i]) <= 0) k--;
            fecho[k++] = p[i];
        }
        // Cadeia superior
        for (int i = p.Count - 2, t = k + 1; i >= 0; i--)
        {
            while (k >= t && Cruz(fecho[k - 2], fecho[k - 1], p[i]) <= 0) k--;
            fecho[k++] = p[i];
        }

        k--; // o último ponto repete o primeiro
        if (k < 3) return null;
        return fecho.Take(k).ToList();
    }

    private static double Cruz((double Lat, double Lon) o, (double Lat, double Lon) a, (double Lat, double Lon) b) =>
        (a.Lat - o.Lat) * (b.Lon - o.Lon) - (a.Lon - o.Lon) * (b.Lat - o.Lat);
}
