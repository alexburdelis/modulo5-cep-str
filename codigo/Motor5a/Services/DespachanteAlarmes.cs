using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Motor5a.Models;

namespace Motor5a.Services;

/// <summary>Alarme que já foi enviado (vai pra tela e pro log).</summary>
public sealed record AlarmeEmitido(
    int IdAlarme,
    DateTime Horario,
    string Uri,
    string Regra,
    int CodigoEvento,
    string Alvo,          // area_afetada ou id_consumidor
    int Quantidade,       // qtd_pacotes_associados ou frequencia_quedas
    int Vertices,         // vértices do polígono (0 = null ou 105/2)
    string Destino,
    int CopiasEnviadas,
    string Json)
{
    public string HorarioTexto => Horario.ToLocalTime().ToString("HH:mm:ss");
    public string Descricao => Uri == "105/2"
        ? $"Oscilação do consumidor {Alvo} ({Quantidade} quedas)"
        : CodigoEvento == 1
            ? $"Abertura em {Alvo} ({Quantidade:N0} casas, {Vertices} vértices)"
            : $"Restabelecimento em {Alvo} ({Quantidade:N0} casas)";
}

/// <summary>
/// E5: monta o JSON do alarme e manda pro Módulo 3 por UDP, 3 cópias iguais.
/// As duas regras chamam os Emitir* direto. Tem um lock aqui pra os id_alarme saírem em ordem
/// e duas rajadas não se misturarem, mas ele só é usado quando sai alarme, não a cada pacote.
/// </summary>
public sealed class DespachanteAlarmes : IDisposable
{
    public const int CopiasPorRajada = 3;

    private static readonly JsonWriterOptions OpcoesJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object trava = new();
    private readonly object travaLog = new();
    private readonly Socket socket;
    private readonly string pastaLog;
    private readonly string arquivoLog;
    private readonly string arquivoUltimoId;
    private volatile IPEndPoint destino;
    private int ultimoId;
    private long falhasEnvio;

    /// <summary>Alarmes enviados; a tela vai tirando daqui no timer.</summary>
    public ConcurrentQueue<AlarmeEmitido> Emitidos { get; } = new();

    public DespachanteAlarmes(IPEndPoint destino, string pastaLog)
    {
        this.destino = destino;
        this.pastaLog = pastaLog;
        arquivoLog = Path.Combine(pastaLog, "alarmes_5a.jsonl");
        arquivoUltimoId = Path.Combine(pastaLog, "ultimo_id_alarme.txt");
        socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

        // Continua a numeração de onde parou. Senão, depois de reiniciar o motor, o Módulo 3
        // poderia achar que um alarme novo é cópia de um antigo (mesmo id_alarme).
        try
        {
            if (File.Exists(arquivoUltimoId) && int.TryParse(File.ReadAllText(arquivoUltimoId).Trim(), out int salvo))
                ultimoId = Math.Max(0, salvo);
        }
        catch (IOException) { }
    }

    public IPEndPoint Destino
    {
        get => destino;
        set => destino = value; // REQ-5.9: dá pra trocar o destino com o motor rodando
    }

    public int UltimoId => Volatile.Read(ref ultimoId);
    public long FalhasEnvio => Interlocked.Read(ref falhasEnvio);
    public string ArquivoLog => arquivoLog;

    /// <summary>
    /// 105/1 da Regra 1: abertura (código 1) ou restabelecimento (código 0).
    /// A lista de IDs não vai no pacote, só no log local.
    /// </summary>
    public AlarmeEmitido EmitirArea(int codigoEvento, string areaAfetada, int qtdCasas,
        IReadOnlyList<(double Lat, double Lon)>? poligono, IEnumerable<int> idsConsumidores)
    {
        return Despachar("105/1", Dicionario.Regra1, codigoEvento, areaAfetada, qtdCasas,
            poligono?.Count ?? 0, idsConsumidores, (w, id, ts) =>
            {
                w.WriteStartObject();
                w.WriteString("URI", "105/1");
                w.WriteNumber("id_alarme", id);
                w.WriteString("timestamp", ts);
                w.WriteNumber("codigo_evento", codigoEvento);
                w.WriteString("causa_raiz", Dicionario.CausaRaiz(codigoEvento));
                w.WriteString("regra_disparada", Dicionario.Regra1);
                w.WriteString("area_afetada", areaAfetada);
                w.WriteNumber("qtd_pacotes_associados", qtdCasas);
                if (poligono is null || poligono.Count < 3)
                {
                    w.WriteNull("poligono");
                }
                else
                {
                    w.WriteStartArray("poligono");
                    foreach ((double lat, double lon) in poligono)
                    {
                        w.WriteStartArray();
                        w.WriteNumberValue(Math.Round(lat, 6));
                        w.WriteNumberValue(Math.Round(lon, 6));
                        w.WriteEndArray();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            });
    }

    /// <summary>105/2 da Regra 2: consumidor oscilando.</summary>
    public AlarmeEmitido EmitirOscilacao(int idConsumidor, int frequenciaQuedas)
    {
        const int codigo = (int)CodigoEvento.OscilacaoIntermitente;
        return Despachar("105/2", Dicionario.Regra2, codigo, idConsumidor.ToString(CultureInfo.InvariantCulture),
            frequenciaQuedas, 0, [idConsumidor], (w, id, ts) =>
            {
                w.WriteStartObject();
                w.WriteString("URI", "105/2");
                w.WriteNumber("id_alarme", id);
                w.WriteString("timestamp", ts);
                w.WriteNumber("codigo_evento", codigo);
                w.WriteString("causa_raiz", Dicionario.CausaRaiz(codigo));
                w.WriteString("regra_disparada", Dicionario.Regra2);
                w.WriteNumber("id_consumidor", idConsumidor);
                w.WriteNumber("frequencia_quedas", frequenciaQuedas);
                w.WriteEndObject();
            });
    }

    private AlarmeEmitido Despachar(string uri, string regra, int codigo, string alvo, int quantidade, int vertices,
        IEnumerable<int> ids, Action<Utf8JsonWriter, int, string> montar)
    {
        int id;
        DateTime agora;
        byte[] datagrama;
        IPEndPoint para;
        int copias = 0;

        // As duas regras podem disparar juntas: o lock garante id_alarme único e rajadas separadas.
        lock (trava)
        {
            id = ++ultimoId;
            agora = DateTime.UtcNow;
            string ts = agora.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

            using (var buffer = new MemoryStream(512))
            {
                using (var w = new Utf8JsonWriter(buffer, OpcoesJson))
                    montar(w, id, ts);
                datagrama = buffer.ToArray();
            }

            // as 3 cópias são o mesmo array, então saem com o mesmo id_alarme e timestamp
            para = destino;
            for (int i = 0; i < CopiasPorRajada; i++)
            {
                try
                {
                    socket.SendTo(datagrama, para);
                    copias++;
                }
                catch (SocketException)
                {
                    Interlocked.Increment(ref falhasEnvio);
                }
            }
        }

        // log e aviso pra tela ficam fora do lock pra não segurar a outra regra
        string json = Encoding.UTF8.GetString(datagrama);
        var alarme = new AlarmeEmitido(id, agora, uri, regra, codigo, alvo, quantidade, vertices,
            para.ToString(), copias, json);

        GravarLog(alarme, ids);
        Emitidos.Enqueue(alarme);
        return alarme;
    }

    /// <summary>
    /// Log local em JSON Lines: o pacote enviado e os id_consumidor do evento, pra conferir com o 5b.
    /// </summary>
    private void GravarLog(AlarmeEmitido alarme, IEnumerable<int> ids)
    {
        try
        {
            using var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer, OpcoesJson))
            {
                w.WriteStartObject();
                w.WriteNumber("id_alarme", alarme.IdAlarme);
                w.WriteString("enviado_em", alarme.Horario.ToString("o", CultureInfo.InvariantCulture));
                w.WriteString("destino", alarme.Destino);
                w.WriteNumber("copias_enviadas", alarme.CopiasEnviadas);
                w.WritePropertyName("pacote");
                w.WriteRawValue(alarme.Json);
                w.WriteStartArray("ids_consumidores");
                foreach (int i in ids.Order()) w.WriteNumberValue(i);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            buffer.WriteByte((byte)'\n');

            lock (travaLog)
            {
                Directory.CreateDirectory(pastaLog);
                using (var arq = new FileStream(arquivoLog, FileMode.Append, FileAccess.Write, FileShare.Read))
                    buffer.WriteTo(arq);
                File.WriteAllText(arquivoUltimoId, Math.Max(alarme.IdAlarme, UltimoId).ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (Exception)
        {
            // erro de disco não pode derrubar a regra, o alarme já saiu
        }
    }

    public void Dispose() => socket.Dispose();
}
