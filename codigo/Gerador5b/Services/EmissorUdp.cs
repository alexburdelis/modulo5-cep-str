using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Gerador5b.Services;

/// <summary>
/// Monta o JSON da URI 105/0 e manda por UDP para o Motor 5a.
/// Cada thread de trabalho cria o seu próprio emissor, então não há socket nem buffer
/// compartilhado entre threads (o mockup usava um Mutex em volta do Send; aqui não precisa).
/// </summary>
public sealed class EmissorUdp : IDisposable
{
    private readonly Socket socket;
    private readonly IPEndPoint destino;
    private readonly ContadoresEnvio contadores;

    // O buffer e o writer são reaproveitados a cada pacote para não gerar lixo
    // a 50 mil pacotes por segundo.
    private readonly MemoryStream buffer = new(256);
    private readonly Utf8JsonWriter escritor;

    private long segundoEmCache = -1;
    private string timestampEmCache = "";

    public EmissorUdp(IPEndPoint destino, ContadoresEnvio contadores)
    {
        this.destino = destino;
        this.contadores = contadores;
        socket = new Socket(destino.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
        {
            SendBufferSize = 4 * 1024 * 1024,
            EnableBroadcast = true
        };
        escritor = new Utf8JsonWriter(buffer);
    }

    /// <summary>Envia um pacote de telemetria. Retorna false se o socket recusou.</summary>
    public bool Enviar(int idConsumidor, string codigoZona, int codigoEvento, double latitude, double longitude)
    {
        // Reaproveita o mesmo buffer a cada pacote (sem alocar, sem trabalho extra para o GC).
        buffer.SetLength(0);
        escritor.Reset(buffer);

        // JSON da URI 105/0, na ordem da Tabela 3.1.1.
        escritor.WriteStartObject();
        escritor.WriteString("URI", "105/0");
        escritor.WriteNumber("id_consumidor", idConsumidor);
        escritor.WriteString("codigo_zona", codigoZona);
        escritor.WriteNumber("codigo_evento", codigoEvento);
        escritor.WriteNumber("latitude", Math.Round(latitude, 6));
        escritor.WriteNumber("longitude", Math.Round(longitude, 6));
        escritor.WriteString("timestamp", TimestampAtual());
        escritor.WriteEndObject();
        escritor.Flush();

        try
        {
            // UDP: não há confirmação de entrega, só sabemos que o socket aceitou o datagrama.
            socket.SendTo(buffer.GetBuffer(), 0, (int)buffer.Length, SocketFlags.None, destino);
            contadores.ContarEnvio();
            return true;
        }
        catch (SocketException)
        {
            // Buffer de envio cheio, rede fora etc. Conta como descartado e segue.
            contadores.ContarDescarte();
            return false;
        }
    }

    // ISO 8601 em UTC com resolução de segundo, igual à Listagem 3.1.1.
    // Só formata a string de novo quando o segundo muda.
    private string TimestampAtual()
    {
        long segundo = DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond;
        if (segundo != segundoEmCache)
        {
            segundoEmCache = segundo;
            timestampEmCache = new DateTime(segundo * TimeSpan.TicksPerSecond, DateTimeKind.Utc)
                .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }
        return timestampEmCache;
    }

    public void Dispose()
    {
        escritor.Dispose();
        buffer.Dispose();
        socket.Dispose();
    }
}
