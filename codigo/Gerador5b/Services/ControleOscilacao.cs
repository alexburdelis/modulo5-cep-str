using System.Net;
using Gerador5b.Models;

namespace Gerador5b.Services;

/// <summary>Dados de um consumidor sob teste da Regra 2.</summary>
public sealed record AlvoOscilacao(
    IPEndPoint Destino,
    int IdConsumidor,
    string CodigoZona,
    double Latitude,
    double Longitude,
    double Jitter);

/// <summary>
/// Controle de oscilação por consumidor (Tabela 2.3.7): liga e desliga um único
/// id_consumidor para exercitar a Regra 2 do Motor 5a. Roda numa tarefa própria,
/// separada da tarefa do lote, e pode ser cancelada pelo botão Parar.
/// </summary>
public sealed class ControleOscilacao
{
    private readonly ContadoresEnvio contadores;
    private int idAtual = -1;
    private int estadoAtual;     // último codigo_evento enviado para o ID (0 ou 1)
    private int ciclosEnviados;  // quantas transições 1 -> 0 já saíram para esse ID

    public ControleOscilacao(ContadoresEnvio contadores) => this.contadores = contadores;

    public int IdAtual => Volatile.Read(ref idAtual);
    public int EstadoAtual => Volatile.Read(ref estadoAtual);
    public int CiclosEnviados => Volatile.Read(ref ciclosEnviados);
    public string? Erro { get; private set; }

    /// <summary>Inverte o estado do consumidor: normal vira falta e vice-versa.</summary>
    public Task Alternar(AlvoOscilacao alvo) =>
        Rodar(alvo, emissor =>
        {
            Enviar(emissor, alvo, EstadoAtual == 1 ? 0 : 1);
            return Task.CompletedTask;
        });

    /// <summary>
    /// Injeta N ciclos de queda: pacote de falta (1), espera, pacote normal (0), espera...
    /// Com 1 ciclo é exatamente o "1 -> 0" pedido para teste rápido; com 3 ciclos e
    /// intervalo de 20 s cobre o critério de aceitação do REQ-5.4 (3 ciclos em 2 min).
    /// </summary>
    public Task InjetarCiclos(AlvoOscilacao alvo, int ciclos, int intervaloMs, CancellationToken token) =>
        Rodar(alvo, async emissor =>
        {
            // Cada volta é um ciclo 1 -> 0, que é o que a Regra 2 do 5a conta.
            // Durante o Task.Delay nenhuma thread fica presa; o token interrompe a espera no Parar.
            for (int c = 0; c < ciclos; c++)
            {
                if (c > 0) await Task.Delay(intervaloMs, token);
                Enviar(emissor, alvo, (int)CodigoEvento.FaltaEnergia);
                await Task.Delay(intervaloMs, token);
                Enviar(emissor, alvo, (int)CodigoEvento.OperacaoNormal);
            }
        });

    // Task.Run usa uma thread do pool: esta tarefa passa quase o tempo todo esperando,
    // então não compensa uma thread dedicada como a do lote.
    private Task Rodar(AlvoOscilacao alvo, Func<EmissorUdp, Task> acao) =>
        Task.Run(async () =>
        {
            Erro = null;
            try
            {
                if (alvo.IdConsumidor != IdAtual)
                {
                    // Trocou de consumidor: começa do zero, considerando que ele está normal.
                    Volatile.Write(ref idAtual, alvo.IdConsumidor);
                    Volatile.Write(ref estadoAtual, 0);
                    Volatile.Write(ref ciclosEnviados, 0);
                }

                // Socket separado do lote; só os contadores são compartilhados (via Interlocked).
                using var emissor = new EmissorUdp(alvo.Destino, contadores);
                await acao(emissor);
            }
            catch (OperationCanceledException)
            {
                // Operador clicou em Parar no meio da injeção; o estado fica onde parou.
            }
            catch (Exception ex)
            {
                Erro = ex.Message;
            }
        });

    private void Enviar(EmissorUdp emissor, AlvoOscilacao alvo, int codigo)
    {
        emissor.Enviar(alvo.IdConsumidor, alvo.CodigoZona, codigo,
            JitterEspacial.Aplicar(alvo.Latitude, alvo.Jitter, Random.Shared),
            JitterEspacial.Aplicar(alvo.Longitude, alvo.Jitter, Random.Shared));

        if (codigo == 0 && EstadoAtual == 1)
            Interlocked.Increment(ref ciclosEnviados);
        Volatile.Write(ref estadoAtual, codigo);
    }
}
