# Gerador 5b — Gerador de Eventos e Telemetria (Módulo 5, TR-05)

Aplicação desktop em C# / .NET 8 com Avalonia UI. Emula a telemetria das 300.000 unidades consumidoras de Uberlândia e envia pacotes JSON URI 105/0 por UDP ao Motor CEP 5a (porta 5005 por padrão).

## Compilar e executar

Requer o SDK do .NET 8.

```bash
cd codigo/Gerador5b
dotnet run -c Release
```

O `config.json` é procurado primeiro na pasta atual e depois ao lado do executável. Se ele não existir, o programa usa os valores nominais da Tabela 2.3.8.

## Estrutura

| Pasta | Conteúdo |
|---|---|
| `Models/` | `Zona`, `CodigoEvento`, `ConfiguracaoGerador` (leitura e gravação do config.json) |
| `Services/` | `EmissorUdp` (JSON 105/0 + socket), `GeradorLote` (thread de envio do lote), `ControleOscilacao` (teste da Regra 2), `ContadoresEnvio` (Interlocked), `JitterEspacial` (Eq. 2 e 3) |
| `Views/` | `MainWindow.axaml` + code-behind (UI Thread, DispatcherTimer de 200 ms) |

## Threads

- **UI Thread**: só trata cliques e, a cada 200 ms (DispatcherTimer), lê os contadores e atualiza a tela e o gráfico. Nunca envia pacote.
- **Thread do lote**: `Task.Factory.StartNew(..., LongRunning)`, ou seja, uma thread dedicada. Ela é cancelada por `CancellationTokenSource` no botão Parar. A taxa, a opção "Manter evento" e os eventos podem ser alterados com o lote rodando: Aplicar evento cria ou altera o evento da zona selecionada (um por zona) e Apagar evento remove o dessa zona. A thread percebe a troca no pacote seguinte e começa um novo ciclo, sem pausa na emissão; a varredura começa pela última zona alterada. O centro do evento deve ficar a até 0,005° do centroide da zona e mais perto dele do que de outra zona.
- **Tarefa de oscilação**: `Task.Run`, separada do lote. Também é cancelada pelo Parar.
- Os contadores de enviados e descartados usam `Interlocked`. Cada tarefa tem o seu próprio socket, então nenhuma trava (lock) entra no caminho do envio.

## Roteiros rápidos

- **Regra 1 (REQ-5.3)**: escolha ZONA_CENTRO, total 300.000, mesma área 0 e Manter evento marcado, e clique em Iniciar. Depois ponha mesma área 1.000, código 1, e clique em Aplicar evento; para restabelecer, Apagar evento da zona. Parar só encerra a emissão: o alarme no 5a continua aberto.
- **Ruído (Cenário 2)**: use Falhas isoladas = 3 e mesma área = 0.
- **Teste negativo**: use código 2 ou 3 nas falhas.
- **Regra 2 (REQ-5.4)**: use id_consumidor 4502, 3 ciclos e intervalo de 20.000 ms. Clique em "Injetar Ciclo de Queda" (são 3 ciclos em cerca de 2 min).
- **Carga (REQ-5.2)**: use total 300.000, taxa 30.000 com Manter evento e, em seguida, mude a taxa para 50.000 com o lote rodando.

No Linux, para rajadas longas a 50 mil/s, pode ser preciso aumentar `net.core.wmem_max` para que o `SendBufferSize` de 4 MB seja aplicado.
