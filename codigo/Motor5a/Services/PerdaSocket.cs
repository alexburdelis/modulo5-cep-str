using System.Globalization;

namespace Motor5a.Services;

/// <summary>
/// Perda no socket (REQ-5.6): pacotes que o kernel jogou fora porque o buffer encheu antes
/// da thread de rede ler. No Linux dá pra ler direto o contador "drops" do /proc/net/udp, que
/// é por socket. Em outro sistema retorna null e a perda sai comparando com o total do 5b.
/// </summary>
public static class PerdaSocket
{
    public static long? Ler(int porta)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            long? total = null;
            foreach (string arquivo in new[] { "/proc/net/udp", "/proc/net/udp6" })
            {
                if (!File.Exists(arquivo)) continue;
                foreach (string linha in File.ReadLines(arquivo).Skip(1))
                {
                    // sl local_address rem_address st tx:rx tr:tm retrnsmt uid timeout inode ref pointer drops
                    string[] c = linha.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (c.Length < 13) continue;
                    int doisPontos = c[1].LastIndexOf(':');
                    if (doisPontos < 0) continue;
                    if (int.Parse(c[1][(doisPontos + 1)..], NumberStyles.HexNumber) != porta) continue;
                    total = (total ?? 0) + long.Parse(c[^1], CultureInfo.InvariantCulture);
                }
            }
            return total;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
