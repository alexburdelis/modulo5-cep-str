namespace Motor5a.Services;

/// <summary>
/// DBSCAN (Ester et al., 1996) sobre pares (latitude, longitude) em graus decimais,
/// com distância euclidiana e raio eps (seção 2.3.3.1).
///
/// O resultado é o mesmo do DBSCAN clássico, mas a busca de vizinhos usa uma grade de células
/// de lado eps/√2. Duas vantagens:
///   - qualquer par de pontos na mesma célula está a menos de eps, então uma célula com minPts
///     pontos ou mais já tem todos os seus pontos como núcleo, sem medir distância nenhuma;
///   - os vizinhos de um ponto só podem estar nas células a até 2 posições da sua (5 × 5).
/// Isso importa porque, num apagão, milhares de pontos caem dentro de um único raio eps
/// (a nuvem do gerador tem lado 0,004° &lt; eps = 0,005°), e o algoritmo ingênuo viraria O(n²).
/// </summary>
public static class Dbscan
{
    public const int Ruido = -1;

    /// <summary>
    /// Agrupa os pontos. Devolve o rótulo de cada ponto (0..nClusters-1, ou -1 para ruído).
    /// </summary>
    public static int[] Agrupar(double[] lat, double[] lon, double eps, int minPts, out int nClusters)
    {
        int n = lat.Length;
        var rotulos = new int[n];
        Array.Fill(rotulos, Ruido);
        nClusters = 0;
        if (n == 0 || eps <= 0) return rotulos;

        double lado = eps / Math.Sqrt(2.0);
        double eps2 = eps * eps;

        // 1) Distribui os pontos nas células da grade.
        var cx = new int[n];
        var cy = new int[n];
        var celulas = new Dictionary<long, Celula>();
        for (int i = 0; i < n; i++)
        {
            cx[i] = (int)Math.Floor(lat[i] / lado);
            cy[i] = (int)Math.Floor(lon[i] / lado);
            long chave = Chave(cx[i], cy[i]);
            if (!celulas.TryGetValue(chave, out Celula? c))
            {
                c = new Celula(celulas.Count);
                celulas.Add(chave, c);
            }
            c.Pontos.Add(i);
        }

        // 2) Pontos núcleo: pelo menos minPts pontos (incluindo ele) a até eps.
        var nucleo = new bool[n];
        for (int i = 0; i < n; i++)
        {
            Celula propria = celulas[Chave(cx[i], cy[i])];
            if (propria.Pontos.Count >= minPts)
            {
                nucleo[i] = true;
                continue;
            }

            int contagem = 0;
            for (int dx = -2; dx <= 2 && contagem < minPts; dx++)
            for (int dy = -2; dy <= 2 && contagem < minPts; dy++)
            {
                if (!celulas.TryGetValue(Chave(cx[i] + dx, cy[i] + dy), out Celula? viz)) continue;
                foreach (int j in viz.Pontos)
                {
                    if (Dist2(lat, lon, i, j) <= eps2 && ++contagem >= minPts) break;
                }
            }
            nucleo[i] = contagem >= minPts;
        }

        foreach (Celula c in celulas.Values)
            foreach (int i in c.Pontos)
                if (nucleo[i]) c.Nucleos.Add(i);

        // 3) Liga células com núcleos a até eps uma da outra (union-find sobre as células).
        var pai = new int[celulas.Count];
        for (int k = 0; k < pai.Length; k++) pai[k] = k;

        foreach (KeyValuePair<long, Celula> par in celulas)
        {
            Celula a = par.Value;
            if (a.Nucleos.Count == 0) continue;
            (int ax, int ay) = DeChave(par.Key);
            for (int dx = -2; dx <= 2; dx++)
            for (int dy = -2; dy <= 2; dy++)
            {
                if (dx == 0 && dy == 0) continue;
                if (!celulas.TryGetValue(Chave(ax + dx, ay + dy), out Celula? b) || b.Nucleos.Count == 0) continue;
                if (b.Indice < a.Indice) continue; // cada par uma vez só
                if (Raiz(pai, a.Indice) == Raiz(pai, b.Indice)) continue;
                if (ExistePar(lat, lon, a.Nucleos, b.Nucleos, eps2))
                    pai[Raiz(pai, a.Indice)] = Raiz(pai, b.Indice);
            }
        }

        // 4) Numera os clusters e rotula os núcleos.
        var numero = new Dictionary<int, int>();
        foreach (Celula c in celulas.Values)
        {
            if (c.Nucleos.Count == 0) continue;
            int raiz = Raiz(pai, c.Indice);
            if (!numero.TryGetValue(raiz, out int rot))
            {
                rot = numero.Count;
                numero.Add(raiz, rot);
            }
            foreach (int i in c.Nucleos) rotulos[i] = rot;
        }
        nClusters = numero.Count;

        // 5) Pontos de borda: não são núcleo, mas estão a até eps de algum núcleo.
        for (int i = 0; i < n; i++)
        {
            if (nucleo[i]) continue;
            for (int dx = -2; dx <= 2 && rotulos[i] == Ruido; dx++)
            for (int dy = -2; dy <= 2 && rotulos[i] == Ruido; dy++)
            {
                if (!celulas.TryGetValue(Chave(cx[i] + dx, cy[i] + dy), out Celula? viz)) continue;
                foreach (int j in viz.Nucleos)
                {
                    if (Dist2(lat, lon, i, j) <= eps2)
                    {
                        rotulos[i] = rotulos[j];
                        break;
                    }
                }
            }
        }

        return rotulos;
    }

    /// <summary>Índices dos pontos do maior cluster (vazio se tudo for ruído).</summary>
    public static List<int> MaiorCluster(int[] rotulos, int nClusters)
    {
        if (nClusters == 0) return [];
        var tamanhos = new int[nClusters];
        foreach (int r in rotulos)
            if (r >= 0) tamanhos[r]++;

        int maior = 0;
        for (int k = 1; k < nClusters; k++)
            if (tamanhos[k] > tamanhos[maior]) maior = k;

        var indices = new List<int>(tamanhos[maior]);
        for (int i = 0; i < rotulos.Length; i++)
            if (rotulos[i] == maior) indices.Add(i);
        return indices;
    }

    private static bool ExistePar(double[] lat, double[] lon, List<int> a, List<int> b, double eps2)
    {
        foreach (int i in a)
            foreach (int j in b)
                if (Dist2(lat, lon, i, j) <= eps2) return true;
        return false;
    }

    private static double Dist2(double[] lat, double[] lon, int i, int j)
    {
        double dl = lat[i] - lat[j];
        double dn = lon[i] - lon[j];
        return dl * dl + dn * dn;
    }

    private static int Raiz(int[] pai, int k)
    {
        while (pai[k] != k)
        {
            pai[k] = pai[pai[k]]; // compressão de caminho
            k = pai[k];
        }
        return k;
    }

    private static long Chave(int x, int y) => ((long)x << 32) | (uint)y;
    private static (int, int) DeChave(long chave) => ((int)(chave >> 32), (int)(uint)chave);

    private sealed class Celula(int indice)
    {
        public int Indice { get; } = indice;
        public List<int> Pontos { get; } = [];
        public List<int> Nucleos { get; } = [];
    }
}
