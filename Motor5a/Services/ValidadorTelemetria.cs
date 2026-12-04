using System.Text;
using System.Text.Json;
using Motor5a.Models;

namespace Motor5a.Services;

/// <summary>
/// Validação do datagrama 105/0 na thread de rede (estado E3, RST-04).
/// Usa Utf8JsonReader direto sobre os bytes recebidos, sem criar strings nem objetos,
/// porque roda até 50 mil vezes por segundo.
/// </summary>
public sealed class ValidadorTelemetria
{
    private readonly byte[][] codigosZona;

    public ValidadorTelemetria(IReadOnlyList<Zona> zonas)
    {
        codigosZona = zonas.Select(z => Encoding.UTF8.GetBytes(z.Codigo)).ToArray();
    }

    /// <summary>
    /// Retorna true se o pacote segue a Tabela 3.1.1: URI "105/0", todos os campos presentes,
    /// codigo_zona conhecido, codigo_evento de 0 a 3 e coordenadas em graus decimais válidos.
    /// </summary>
    public bool TentarLer(ReadOnlySpan<byte> dados, long chegada, out Telemetria pacote)
    {
        pacote = default;

        bool uriOk = false, temTimestamp = false;
        int id = -1, evento = -1, zona = -1;
        double lat = double.NaN, lon = double.NaN;

        try
        {
            var r = new Utf8JsonReader(dados);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return false;

            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                if (r.ValueTextEquals("URI"u8))
                {
                    r.Read();
                    uriOk = r.TokenType == JsonTokenType.String && r.ValueTextEquals("105/0"u8);
                }
                else if (r.ValueTextEquals("id_consumidor"u8))
                {
                    r.Read();
                    if (r.TokenType != JsonTokenType.Number || !r.TryGetInt32(out id)) return false;
                }
                else if (r.ValueTextEquals("codigo_zona"u8))
                {
                    r.Read();
                    if (r.TokenType != JsonTokenType.String) return false;
                    for (int i = 0; i < codigosZona.Length; i++)
                    {
                        if (r.ValueTextEquals(codigosZona[i])) { zona = i; break; }
                    }
                }
                else if (r.ValueTextEquals("codigo_evento"u8))
                {
                    r.Read();
                    if (r.TokenType != JsonTokenType.Number || !r.TryGetInt32(out evento)) return false;
                }
                else if (r.ValueTextEquals("latitude"u8))
                {
                    r.Read();
                    if (r.TokenType != JsonTokenType.Number || !r.TryGetDouble(out lat)) return false;
                }
                else if (r.ValueTextEquals("longitude"u8))
                {
                    r.Read();
                    if (r.TokenType != JsonTokenType.Number || !r.TryGetDouble(out lon)) return false;
                }
                else if (r.ValueTextEquals("timestamp"u8))
                {
                    r.Read();
                    temTimestamp = r.TokenType == JsonTokenType.String;
                }
                else
                {
                    r.Read(); // campo extra: ignora o valor, seja ele qual for
                    r.Skip();
                }
            }
        }
        catch (JsonException)
        {
            return false; // JSON truncado ou malformado
        }

        if (!uriOk || !temTimestamp) return false;
        if (id < 1 || zona < 0 || evento is < 0 or > 3) return false;
        if (!(lat >= -90 && lat <= 90) || !(lon >= -180 && lon <= 180)) return false; // pega NaN também

        pacote = new Telemetria(id, (short)zona, (byte)evento, lat, lon, chegada);
        return true;
    }
}
