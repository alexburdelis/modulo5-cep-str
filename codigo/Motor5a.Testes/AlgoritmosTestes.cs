using Motor5a.Models;
using Motor5a.Services;

namespace Motor5a.Testes;

/// <summary>Funções puras: limiar dinâmico (Equação 1), DBSCAN e fecho convexo.</summary>
public class AlgoritmosTestes
{
    [Theory]
    [InlineData(0.010, 50000, 500)] // zona de referência: 1% de 50.000
    [InlineData(0.015, 50000, 750)] // limite superior da faixa de p_limiar
    [InlineData(0.010, 1000, 20)]   // zona pequena: prevalece o piso N_piso
    public void Equacao1_LimiarDinamico(double pLimiar, int unidades, int esperado)
    {
        var p = new ParametrosRegra1(10, pLimiar, 20, 0.005, 5);
        Assert.Equal(esperado, p.NLim(unidades));
    }

    [Fact]
    public void Dbscan_NuvemDensaViraUmCluster_PontosIsoladosViramRuido()
    {
        var r = new Random(1);
        var lat = new List<double>();
        var lon = new List<double>();
        for (int i = 0; i < 300; i++)
        {
            var (a, b) = Apoio.Jitter(r, -18.9050, -48.2500, 0.002); // nuvem de um apagão
            lat.Add(a); lon.Add(b);
        }
        // 5 casas isoladas, a ~2 km da nuvem e umas das outras
        double[,] isoladas = { { -18.88, -48.22 }, { -18.93, -48.22 }, { -18.88, -48.28 }, { -18.93, -48.28 }, { -18.86, -48.25 } };
        for (int i = 0; i < 5; i++) { lat.Add(isoladas[i, 0]); lon.Add(isoladas[i, 1]); }

        int[] rotulos = Dbscan.Agrupar(lat.ToArray(), lon.ToArray(), eps: 0.005, minPts: 5, out int nClusters);

        Assert.Equal(1, nClusters);
        Assert.Equal(300, Dbscan.MaiorCluster(rotulos, nClusters).Count);
        for (int i = 300; i < 305; i++) Assert.Equal(Dbscan.Ruido, rotulos[i]);
    }

    [Fact]
    public void Dbscan_FaltasEspalhadasPelaZona_NaoFormamCluster()
    {
        var r = new Random(2);
        var lat = new double[100];
        var lon = new double[100];
        for (int i = 0; i < 100; i++) (lat[i], lon[i]) = Apoio.Jitter(r, -18.9050, -48.2500, 0.1);

        int[] rotulos = Dbscan.Agrupar(lat, lon, 0.005, 5, out int nClusters);

        Assert.Equal(0, nClusters);
        Assert.All(rotulos, x => Assert.Equal(Dbscan.Ruido, x));
    }

    [Fact]
    public void FechoConvexo_PontosInternosNaoViramVertices()
    {
        var pontos = new List<(double, double)>
        {
            (0, 0), (0, 1), (1, 1), (1, 0), // cantos do quadrado
            (0.5, 0.5), (0.2, 0.7),         // internos
            (0, 0.5),                       // no meio de uma aresta
        };

        var fecho = FechoConvexo.Calcular(pontos);

        Assert.NotNull(fecho);
        Assert.Equal(4, fecho!.Count);
        Assert.Equal(fecho.Count, fecho.Distinct().Count()); // não repete o primeiro vértice no fim
        Assert.DoesNotContain((0.5, 0.5), fecho);
    }

    [Fact]
    public void FechoConvexo_PontosColineares_DevolveNull()
    {
        Assert.Null(FechoConvexo.Calcular([(0, 0), (1, 1), (2, 2)]));
    }
}
