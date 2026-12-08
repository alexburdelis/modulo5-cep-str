using Motor5a.Models;

namespace Motor5a.Services;

/// <summary>
/// Cursor de leitura de uma regra na fila compartilhada (Tabela 2.3.1).
/// </summary>
public sealed class LeitorFila
{
    internal long posicao;     // próxima posição a ler
    internal long descartados; // pacotes que a rede sobrescreveu antes desta regra ler (RST-02)

    public LeitorFila(string nome) => Nome = nome;

    public string Nome { get; }
    public long Descartados => Interlocked.Read(ref descartados);
}

/// <summary>
/// Fila compartilhada do Motor 5a: buffer circular em RAM, com um escritor (thread de rede)
/// e um cursor de leitura por regra, de modo que as duas regras recebem todos os pacotes
/// (seção 2.3.1).
///
/// Não há lock. O escritor só publica a nova cabeça depois de gravar o slot, e o leitor só
/// avança o próprio cursor com CompareExchange depois de copiar o slot.
///
/// Fila cheia (RST-02): a thread de rede não pode bloquear. Se uma regra ficou uma volta inteira
/// para trás, o escritor empurra o cursor dela uma posição (CompareExchange), contando um descarte,
/// e grava por cima do pacote mais antigo que ela ainda não leu. Se a regra estava copiando
/// justamente esse slot, o CompareExchange dela falha e a cópia (possivelmente rasgada) é jogada fora.
/// </summary>
public sealed class FilaCompartilhada
{
    /// <summary>
    /// 2^20 = 1.048.576 pacotes (32 bytes cada, cerca de 32 MB): 35 s de folga a 30 mil pacotes/s
    /// e 21 s a 50 mil pacotes/s, alocados uma vez em E1.
    /// </summary>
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
        // Antes de gravar, confere se algum leitor ficou uma volta inteira para trás.
        // Se ficou, empurra o cursor dele em vez de esperar (RST-02).
        foreach (LeitorFila l in leitores)
        {
            while (true)
            {
                long c = Volatile.Read(ref l.posicao);
                if (h - c < slots.Length) break;                     // há espaço para este leitor
                if (Interlocked.CompareExchange(ref l.posicao, c + 1, c) == c)
                {
                    Interlocked.Increment(ref l.descartados);         // descarta o mais antigo
                    break;
                }
                // O leitor avançou sozinho entre a leitura e o CAS: confere de novo.
            }
        }
        // Grava o slot primeiro e só depois publica a nova cabeça: assim nenhum leitor
        // enxerga uma posição que ainda não foi escrita.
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
            // Copia o slot e só então avança o cursor. O CompareExchange falha se a rede
            // empurrou o cursor nesse meio tempo (a cópia pode estar rasgada).
            item = slots[c & mascara];
            if (Interlocked.CompareExchange(ref leitor.posicao, c + 1, c) == c)
                return true;
            // A rede passou por cima deste slot enquanto copiávamos: tenta o próximo.
        }
    }
}
