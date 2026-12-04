namespace Gerador5b.Services;

/// <summary>
/// Contadores compartilhados entre as threads de envio e a UI Thread (Tabela 2.3.6).
/// As threads de trabalho só incrementam com Interlocked; a tela só lê, pelo DispatcherTimer.
/// Ninguém espera ninguém, e não existe lock no caminho do envio.
/// </summary>
public sealed class ContadoresEnvio
{
    private long enviados;
    private long descartados;

    public long Enviados => Interlocked.Read(ref enviados);

    /// <summary>Pacotes cuja emissão falhou ou foi recusada pelo socket.</summary>
    public long Descartados => Interlocked.Read(ref descartados);

    public void ContarEnvio() => Interlocked.Increment(ref enviados);
    public void ContarDescarte() => Interlocked.Increment(ref descartados);
}
