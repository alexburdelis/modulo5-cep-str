using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gerador5b.Models;

/// <summary>
/// Parâmetros do Gerador 5b lidos do config.json (Listagem 2.3.1 do TR-05).
/// O mesmo arquivo é usado pelo Motor 5a, então na hora de salvar só mexemos nas
/// chaves do gerador e no destino da telemetria; as seções das regras ficam intactas.
/// </summary>
public sealed class ConfiguracaoGerador
{
    public const string NomeArquivo = "config.json";

    private static readonly JsonDocumentOptions OpcoesLeitura = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public string IpMotor { get; set; } = "127.0.0.1";
    public int PortaMotor { get; set; } = 5005;
    public int TaxaNominal { get; set; } = 30_000;
    public int TaxaEstresse { get; set; } = 50_000;
    public double Jitter { get; set; } = 0.002;
    public double JitterIsolado { get; set; } = 0.02;
    public int LoteTotal { get; set; } = 300_000;
    public int LoteMesmaArea { get; set; } = 1_000;
    public int LoteIsolados { get; set; } = 0;
    public List<Zona> Zonas { get; set; } = ZonasPadrao();

    /// <summary>Arquivo de onde a configuração veio (e para onde será salva).</summary>
    public string? Caminho { get; private set; }

    // Valores nominais da Tabela 2.3.8, usados quando não há config.json.
    public static List<Zona> ZonasPadrao() =>
    [
        new Zona("ZONA_CENTRO",   "Centro Urbano",       -18.9186, -48.2772,      1,  50_000),
        new Zona("ZONA_SUDOESTE", "Sudoeste",            -18.9350, -48.2950, 50_001, 100_000),
        new Zona("ZONA_LESTE",    "Santa Mônica",        -18.9050, -48.2500, 100_001, 150_000),
        new Zona("ZONA_NORTE",    "Distrito Industrial", -18.9000, -48.2800, 150_001, 200_000),
        new Zona("ZONA_SUL",      "Sul",                 -18.9500, -48.2700, 200_001, 250_000),
        new Zona("ZONA_OESTE",    "Oeste",               -18.9200, -48.3100, 250_001, 300_000),
    ];

    /// <summary>
    /// Procura o config.json primeiro na pasta de trabalho (útil com "dotnet run")
    /// e depois ao lado do executável. Se não achar ou der erro, volta aos valores nominais.
    /// </summary>
    public static ConfiguracaoGerador Carregar(out string mensagem)
    {
        string? caminho = LocalizarArquivo();
        if (caminho is null)
        {
            mensagem = "config.json não encontrado; usando os valores nominais do TR-05.";
            return new ConfiguracaoGerador { Caminho = Path.Combine(Directory.GetCurrentDirectory(), NomeArquivo) };
        }

        var cfg = new ConfiguracaoGerador { Caminho = caminho };
        try
        {
            JsonNode? raiz = JsonNode.Parse(File.ReadAllText(caminho), documentOptions: OpcoesLeitura);
            JsonNode? rede = raiz?["rede"];
            JsonNode? ger = raiz?["gerador"];
            JsonNode? lote = ger?["lote"];

            cfg.IpMotor = Ler(rede, "ip_motor_5a", cfg.IpMotor);
            cfg.PortaMotor = Ler(rede, "porta_escuta_motor_5a", cfg.PortaMotor);
            cfg.TaxaNominal = Ler(ger, "taxa_nominal_pps", cfg.TaxaNominal);
            cfg.TaxaEstresse = Ler(ger, "taxa_estresse_pps", cfg.TaxaEstresse);
            cfg.Jitter = Ler(ger, "jitter_graus", cfg.Jitter);
            cfg.JitterIsolado = Ler(ger, "jitter_isolado_graus", cfg.JitterIsolado);
            cfg.LoteTotal = Ler(lote, "total", cfg.LoteTotal);
            cfg.LoteMesmaArea = Ler(lote, "mesma_area", cfg.LoteMesmaArea);
            cfg.LoteIsolados = Ler(lote, "isolados", cfg.LoteIsolados);

            if (ger?["zonas"] is JsonArray lista)
            {
                var zonas = new List<Zona>();
                foreach (JsonNode? item in lista)
                {
                    string codigo = Ler(item, "codigo", "");
                    int ini = Ler(item, "id_ini", 0);
                    int fim = Ler(item, "id_fim", -1);
                    if (codigo.Length == 0 || fim < ini) continue; // zona mal formada: ignora

                    string nome = Ler(item, "nome", NomePadrao(codigo));
                    zonas.Add(new Zona(codigo, nome, Ler(item, "lat", 0.0), Ler(item, "lon", 0.0), ini, fim));
                }
                if (zonas.Count > 0) cfg.Zonas = zonas;
            }

            mensagem = $"Configuração carregada de {caminho}";
            return cfg;
        }
        catch (Exception ex)
        {
            mensagem = $"Erro ao ler {caminho} ({ex.Message}); usando os valores nominais.";
            return new ConfiguracaoGerador { Caminho = caminho };
        }
    }

    public void Salvar()
    {
        string caminho = Caminho ?? Path.Combine(Directory.GetCurrentDirectory(), NomeArquivo);

        JsonObject raiz;
        try
        {
            raiz = File.Exists(caminho)
                ? JsonNode.Parse(File.ReadAllText(caminho), documentOptions: OpcoesLeitura) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch (JsonException)
        {
            raiz = new JsonObject(); // arquivo corrompido: reescreve do zero
        }

        JsonObject rede = Secao(raiz, "rede");
        rede["ip_motor_5a"] = IpMotor;
        rede["porta_escuta_motor_5a"] = PortaMotor;

        JsonObject ger = Secao(raiz, "gerador");
        ger["taxa_nominal_pps"] = TaxaNominal;
        ger["taxa_estresse_pps"] = TaxaEstresse;
        ger["jitter_graus"] = Jitter;
        ger["jitter_isolado_graus"] = JitterIsolado;
        ger["lote"] = new JsonObject
        {
            ["total"] = LoteTotal,
            ["mesma_area"] = LoteMesmaArea,
            ["isolados"] = LoteIsolados
        };

        var zonas = new JsonArray();
        foreach (Zona z in Zonas)
        {
            zonas.Add(new JsonObject
            {
                ["codigo"] = z.Codigo,
                ["nome"] = z.Nome,
                ["lat"] = z.Lat,
                ["lon"] = z.Lon,
                ["id_ini"] = z.IdIni,
                ["id_fim"] = z.IdFim
            });
        }
        ger["zonas"] = zonas;

        var opcoes = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping // mantém "Mônica" legível no arquivo
        };
        File.WriteAllText(caminho, raiz.ToJsonString(opcoes));
        Caminho = caminho;
    }

    private static string? LocalizarArquivo()
    {
        string[] candidatos =
        [
            Path.Combine(Directory.GetCurrentDirectory(), NomeArquivo),
            Path.Combine(AppContext.BaseDirectory, NomeArquivo)
        ];
        return candidatos.FirstOrDefault(File.Exists);
    }

    private static string NomePadrao(string codigo) =>
        ZonasPadrao().FirstOrDefault(z => z.Codigo == codigo)?.Nome ?? codigo;

    private static T Ler<T>(JsonNode? no, string chave, T padrao)
    {
        try
        {
            JsonNode? valor = no?[chave];
            return valor is null ? padrao : valor.GetValue<T>();
        }
        catch (Exception)
        {
            return padrao; // tipo errado ou nó que não é objeto: fica o padrão
        }
    }

    private static JsonObject Secao(JsonObject raiz, string nome)
    {
        if (raiz[nome] is JsonObject existente) return existente;
        var nova = new JsonObject();
        raiz[nome] = nova;
        return nova;
    }
}
