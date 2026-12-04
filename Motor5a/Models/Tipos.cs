namespace Motor5a.Models;

/// <summary>Dicionário de codigo_evento e causa_raiz (Tabela 3.1.2 do TR-05).</summary>
public enum CodigoEvento
{
    OperacaoNormal = 0,
    FaltaEnergia = 1,
    CurtoCircuito = 2,
    OscilacaoIntermitente = 3
}

public static class Dicionario
{
    public static string CausaRaiz(int codigo) => codigo switch
    {
        0 => "Operacao_Normal",
        1 => "Falta_Energia",
        2 => "Curto_Circuito",
        3 => "Oscilacao_Intermitente",
        _ => "Desconhecido"
    };

    // Tabela 3.1.3
    public const string Regra1 = "REGRA_1_VOLUME";
    public const string Regra2 = "REGRA_2_OSCILACAO";
}

/// <summary>Estados do ciclo de vida do Motor 5a (Figura 2.3.2 e Tabela 2.3.3).</summary>
public enum EstadoMotor
{
    Parado,         // antes do primeiro Iniciar
    E1_Inicializacao,
    E2_ErroRede,
    E3_Execucao,    // E3, E4a/E4b e E5 rodam juntos em laço (threads concorrentes)
    E6_Encerrado
}

/// <summary>Estado de evento de cada zona na Regra 1 (Tabela 2.3.4).</summary>
public enum EstadoZona
{
    OPERACAO_NORMAL,
    EM_ALARME
}

/// <summary>
/// Pacote 105/0 já validado pela thread de rede. É um struct pequeno (sem string)
/// para a fila não gerar lixo a 50 mil pacotes/s: o codigo_zona vira o índice da zona.
/// </summary>
public readonly record struct Telemetria(
    int IdConsumidor,
    short IndiceZona,
    byte CodigoEvento,
    double Latitude,
    double Longitude,
    long Chegada); // Stopwatch.GetTimestamp() no momento da recepção

/// <summary>Limiares da Regra 1 (Tabela 2.3.2). Imutável: a IHM troca o objeto inteiro.</summary>
public sealed record ParametrosRegra1(double JanelaSegundos, double PLimiar, int NPiso, double Eps, int MinPts)
{
    /// <summary>Equação 1: N_lim(z) = max(N_piso, ⌈p_limiar · U_z⌉).</summary>
    public int NLim(int unidadesZona)
    {
        // O arredondamento antes do teto evita que 0.01 * 50000 vire 501 por erro de ponto flutuante.
        double produto = Math.Round(PLimiar * unidadesZona, 9);
        return Math.Max(NPiso, (int)Math.Ceiling(produto));
    }
}

/// <summary>Limiares da Regra 2 (Tabela 2.3.2).</summary>
public sealed record ParametrosRegra2(double JanelaSegundos, int KQuedas);
