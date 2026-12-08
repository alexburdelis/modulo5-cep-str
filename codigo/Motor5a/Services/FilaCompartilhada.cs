using Motor5a.Models;

namespace Motor5a.Services;

/// <summary>Cursor de leitura de uma regra na fila.</summary>
public sealed class LeitorFila
{
    internal long posicao;     // próxima posição a ler
    internal long descartados; // pacotes que a rede sobrescreveu antes dessa regra ler (RST-02)

    public LeitorFila(string nome) => Nome = nome;

    public string Nome { get; }
    public long Descartados => Interlocked.Read(ref descartados);
}

/// <summary>
/// Buffer circular compartilhado: a thread de rede escreve e cada regra lê com o seu próprio
/// cursor, então as duas recebem todos os pacotes. Não usa lock: a rede grava o slot e só
/// depois avança a cabeça, e a regra copia o slot e só depois avança o cursor (CompareExchange).
///
/// Fila cheia (RST-02): a rede não pode esperar. Se uma regra ficou uma volta inteira atrasada,
/// a rede empurra o cursor dela, conta um descarte e escreve por cima do mais antigo. Se a regra
/// estava copiando justo esse slot, o CompareExchange dela falha e ela joga a cópia fora.
/// </summary>
public sealed class FilaCompartilhada
{
    // 2^20 slots de 32 bytes (~32 MB), alocados uma vez em E1: uns 35 s de folga a 30 mil/s
    // e 21 s a 50 mil/s.
    public const int CapacidadePadrao = 1 << 20;

    private readonly Telemetria[] slots;
    private readonly long mascara;
    private readonly LeitorFila[] leitores;
    private long cabeca; // próxima posição a escrever; só a thread de rede escreve

    public FilaCompartilhada(int capacidade, params LeitorFila[] leitores)
    {
        if (capacidade <= 0 || (capacidade & (capacidade - 1)) != 0)
            throw new ArgumentException("A capacidade precisa ser potência de 2.", nameof(capacidade));
        slots = new Telemetria[capacidade];
        mascara = capacidade - 1;
        this.leitores = leitores;
    }

    public int Capacidade => slots.Length;
    public long Publicados => Volatile.Read(ref cabeca);

    /// <summary>Pacotes ainda não lidos por esta regra.</summary>
    public long Pendentes(LeitorFila leitor) => Math.Max(0, Publicados - Volatile.Read(ref leitor.posicao));

    /// <summary>Chamado só pela thread de rede. Nunca bloqueia.</summary>
    public void Publicar(in Telemetria item)
    {
        long h = cabeca;
        // antes de gravar, vê se algum leitor ficou uma volta inteira pra trás;
        // se ficou, empurra o cursor dele em vez de esperar
        foreach (LeitorFila l in leitores)
        {
            while (true)
            {
                long c = Volatile.Read(ref l.posicao);
                if (h - c < slots.Length) break;                     // tem espaço pra esse leitor
                if (Interlocked.CompareExchange(ref l.posicao, c + 1, c) == c)
                {
                    Interlocked.Increment(ref l.descartados);         // descarta o mais antigo
                    break;
                }
                // o leitor andou sozinho entre a leitura e o CAS, confere de novo
            }
        }
        // grava o slot antes de publicar a cabeça, senão um leitor podia pegar um slot vazio
        slots[h & mascara] = item;
        Volatile.Write(ref cabeca, h + 1);
    }

    /// <summary>Chamado só pela thread da regra dona do cursor.</summary>
    public bool TentarLer(LeitorFila leitor, out Telemetria item)
    {
        while (true)
        {
            long c = Volatile.Read(ref leitor.posicao);
            if (c >= Volatile.Read(ref cabeca))
            {
                item = default;
                return false;
            }
            // copia e só depois avança o cursor. Se a rede empurrou o cursor nesse meio tempo,
            // o CompareExchange falha (a cópia pode ter vindo pela metade)
            item = slots[c & mascara];
            if (Interlocked.CompareExchange(ref leitor.posicao, c + 1, c) == c)
                return true;
            // a rede escreveu por cima enquanto a gente copiava, tenta o próximo
        }
    }
}
