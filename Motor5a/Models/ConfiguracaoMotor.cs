using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Motor5a.Models;

/// <summary>
/// Parâmetros do Motor 5a lidos do config.json (Listagem 2.3.1 do TR-05).
/// O arquivo é o mesmo do Gerador 5b: ao salvar, só as chaves do motor (rede de recepção,
/// destino do Módulo 3 e regras) são reescritas; a seção "gerador" fica intacta.
/// </summary>
public sealed class ConfiguracaoMotor
{
    public const string NomeArquivo = "config.json";

    private static readonly JsonDocumentOptions OpcoesLeitura = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    // rede
    public int PortaEscuta { get; set; } = 5005;
    public string IpModulo3 { get; set; } = "127.0.0.1";
    public int PortaModulo3 { get; set; } = 333;
    public int BufferRecepcao { get; set; } = 8 * 1024 * 1024;
    public int TentativasBind { get; set; } = 5;

    // regra_1
    public double T { get; set; } = 10;
    public double PLimiar { get; set; } = 0.010;
    public int NPiso { get; set; } = 20;
    public double Eps { get; set; } = 0.005;
    public int MinPts { get; set; } = 5;

    // regra_2
    public double TOsc { get; set; } = 300;
    public int KQuedas { get; set; } = 3;

    /// <summary>Zonas da seção "gerador" (só leitura no motor; quem edita é a IHM do 5b).</summary>
    public List<Zona> Zonas { get; set; } = ZonasPadrao();

    public string? Caminho { get; private set; }

    public static List<Zona> ZonasPadrao() =>
    [
        new Zona("ZONA_CENTRO",   "Centro Urbano",       -18.9186, -48.2772,       1,  50_000),
        new Zona("ZONA_SUDOESTE", "Sudoeste",            -18.9350, -48.2950,  50_001, 100_000),
        new Zona("ZONA_LESTE",    "Santa Mônica",        -18.9050, -48.2500, 100_001, 150_000),
        new Zona("ZONA_NORTE",    "Distrito Industrial", -18.9000, -48.2800, 150_001, 200_000),
        new Zona("ZONA_SUL",      "Sul",                 -18.9500, -48.2700, 200_001, 250_000),
        new Zona("ZONA_OESTE",    "Oeste",               -18.9200, -48.3100, 250_001, 300_000),
    ];

    public ParametrosRegra1 Regra1() => new(T, PLimiar, NPiso, Eps, MinPts);
    public ParametrosRegra2 Regra2() => new(TOsc, KQuedas);

    /// <summary>Procura o config.json na pasta atual e depois ao lado do executável.</summary>
    public static ConfiguracaoMotor Carregar(out string mensagem)
    {
        string? caminho = LocalizarArquivo();
        if (caminho is null)
        {
            mensagem = "config.json não encontrado; usando os valores nominais do TR-05.";
            return new ConfiguracaoMotor { Caminho = Path.Combine(Directory.GetCurrentDirectory(), NomeArquivo) };
        }

        var cfg = new ConfiguracaoMotor { Caminho = caminho };
        try
        {
            JsonNode? raiz = JsonNode.Parse(File.ReadAllText(caminho), documentOptions: OpcoesLeitura);
            JsonNode? rede = raiz?["rede"];
            JsonNode? r1 = raiz?["regra_1"];
            JsonNode? r2 = raiz?["regra_2"];

            cfg.PortaEscuta = Ler(rede, "porta_escuta_motor_5a", cfg.PortaEscuta);
            cfg.IpModulo3 = Ler(rede, "ip_modulo_3", cfg.IpModulo3);
            cfg.PortaModulo3 = Ler(rede, "porta_destino_modulo_3", cfg.PortaModulo3);
            cfg.BufferRecepcao = Ler(rede, "socket_buffer_recepcao_bytes", cfg.BufferRecepcao);
            cfg.TentativasBind = Ler(rede, "tentativas_bind", cfg.TentativasBind);

            cfg.T = Ler(r1, "T_s", cfg.T);
            cfg.PLimiar = Ler(r1, "p_limiar", cfg.PLimiar);
            cfg.NPiso = Ler(r1, "N_piso", cfg.NPiso);
            cfg.Eps = Ler(r1, "eps", cfg.Eps);
            cfg.MinPts = Ler(r1, "minPts", cfg.MinPts);

            cfg.TOsc = Ler(r2, "T_osc_s", cfg.TOsc);
            cfg.KQuedas = Ler(r2, "K_quedas", cfg.KQuedas);

            if (raiz?["gerador"]?["zonas"] is JsonArray lista)
            {
                var zonas = new List<Zona>();
                foreach (JsonNode? item in lista)
                {
                    string codigo = Ler(item, "codigo", "");
                    int ini = Ler(item, "id_ini", 0);
                    int fim = Ler(item, "id_fim", -1);
                    if (codigo.Length == 0 || fim < ini) continue;
                    string nome = Ler(item, "nome", ZonasPadrao().FirstOrDefault(z => z.Codigo == codigo)?.Nome ?? codigo);
                    zonas.Add(new Zona(codigo, nome, Ler(item, "lat", 0.0), Ler(item, "lon", 0.0), ini, fim));
                }
                if (zonas.Count > 0) cfg.Zonas = zonas;
            }

            string aviso = cfg.Normalizar();
            mensagem = $"Configuração carregada de {caminho}" + aviso;
            return cfg;
        }
        catch (Exception ex)
        {
            mensagem = $"Erro ao ler {caminho} ({ex.Message}); usando os valores nominais.";
            return new ConfiguracaoMotor { Caminho = caminho };
        }
    }

    /// <summary>Traz para as faixas válidas os valores fora do esperado e diz o que mudou.</summary>
    private string Normalizar()
    {
        var avisos = new List<string>();
        if (PLimiar is < 0.010 or > 0.015)
        {
            avisos.Add($"p_limiar {PLimiar} fora da faixa 1,0%–1,5%");
            PLimiar = Math.Clamp(PLimiar, 0.010, 0.015);
        }
        if (PortaEscuta is < 1 or > 65535) { avisos.Add("porta de escuta inválida"); PortaEscuta = 5005; }
        if (PortaModulo3 is < 1 or > 65535) { avisos.Add("porta do Módulo 3 inválida"); PortaModulo3 = 333; }
        TentativasBind = Math.Clamp(TentativasBind, 1, 50);
        NPiso = Math.Max(1, NPiso);
        MinPts = Math.Max(1, MinPts);
        KQuedas = Math.Max(1, KQuedas);
        return avisos.Count == 0 ? "" : " (ajustado: " + string.Join("; ", avisos) + ")";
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
            raiz = new JsonObject();
        }

        JsonObject rede = Secao(raiz, "rede");
        rede["porta_escuta_motor_5a"] = PortaEscuta;
        rede["ip_modulo_3"] = IpModulo3;
        rede["porta_destino_modulo_3"] = PortaModulo3;
        rede["socket_buffer_recepcao_bytes"] = BufferRecepcao;
        rede["tentativas_bind"] = TentativasBind;

        JsonObject r1 = Secao(raiz, "regra_1");
        r1["T_s"] = T;
        r1["p_limiar"] = PLimiar;
        r1["N_piso"] = NPiso;
        r1["eps"] = Eps;
        r1["minPts"] = MinPts;

        JsonObject r2 = Secao(raiz, "regra_2");
        r2["T_osc_s"] = TOsc;
        r2["K_quedas"] = KQuedas;

        var opcoes = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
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

    private static T Ler<T>(JsonNode? no, string chave, T padrao)
    {
        try
        {
            JsonNode? valor = no?[chave];
            return valor is null ? padrao : valor.GetValue<T>();
        }
        catch (Exception)
        {
            // "T_s": 10 é lido como int pelo JsonNode; para double tenta a conversão numérica.
            try
            {
                if (typeof(T) == typeof(double) && no?[chave] is JsonValue v && v.TryGetValue(out int inteiro))
                    return (T)(object)(double)inteiro;
            }
            catch (Exception) { }
            return padrao;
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
