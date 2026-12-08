# Motor 5a — Motor CEP de causas raízes (Módulo 5, TR-05)

Aplicação desktop em C# / .NET 8 com Avalonia UI, no mesmo padrão do Gerador 5b. Recebe a telemetria URI 105/0 do Gerador 5b por UDP (porta 5005), aplica a Regra 1 (apagão por área, DBSCAN e limiar dinâmico) e a Regra 2 (oscilação por consumidor) em threads próprias e envia os alarmes 105/1 e 105/2 ao Módulo 3 (porta 333), em rajada de 3 datagramas idênticos.

## Compilar e executar

Requer o SDK do .NET 8.

```bash
cd Motor5a
dotnet run -c Release
```

O `config.json` é o mesmo arquivo do gerador (Listagem 2.3.1). Ele é procurado primeiro na pasta atual e depois ao lado do executável. O motor lê as seções `rede`, `regra_1` e `regra_2` e as zonas de `gerador.zonas` (de onde sai U_z). Ao salvar pela IHM, só as chaves do motor são reescritas e a seção do gerador é preservada.

No Linux, o buffer de recepção efetivo é limitado por `net.core.rmem_max`. Para os 8 MB do `config.json`:

```bash
sudo sysctl -w net.core.rmem_max=8388608
```

A IHM mostra o valor efetivo logo abaixo do botão Iniciar.

## Estrutura

| Pasta | Conteúdo |
|---|---|
| `Models/` | `Zona`, `ConfiguracaoMotor` (config.json), `Tipos` (Telemetria, parâmetros das regras, estados E1–E6 e da zona, dicionário da Tabela 3.1.2) |
| `Services/` | `MotorCep` (máquina de estados E1–E6 e threads), `FilaCompartilhada` (buffer circular com um cursor por regra), `ValidadorTelemetria` (schema 105/0), `Regra1Volume`, `Dbscan`, `FechoConvexo`, `Regra2Oscilacao`, `DespachanteAlarmes` (E5, JSON 105/1 e 105/2, rajada de 3, log), `PerdaSocket` |
| `Views/` | `MainWindow.axaml` + code-behind (UI Thread, DispatcherTimer de 200 ms) |
| `tools/` | `escutar_modulo3.py`: Módulo 3 de teste que valida o schema e a rajada de 3 cópias |

## Threads (Figura 2.3.1)

- **5a-Rede** (`System.Threading.Thread`): faz o bind (E1), as novas tentativas com backoff (E2) e a recepção (E3). Valida cada datagrama com `Utf8JsonReader`, sem alocar memória, e publica na fila. Nunca executa regra e nunca bloqueia na fila.
- **Fila compartilhada**: buffer circular de 2^20 pacotes alocado em E1. Cada regra tem o seu cursor, então as duas recebem todos os pacotes. Não usa lock. Se uma regra ficar uma volta inteira para trás, o pacote mais antigo que ela não leu é descartado e contado (RST-02).
- **5a-Regra1** e **5a-Regra2**: uma thread para cada regra (REQ-5.5). Os nomes aparecem em `ps -T -p <pid>`.
- **E5 (despacho)**: as duas regras chamam o `DespachanteAlarmes`, que atribui o `id_alarme` e envia as 3 cópias sob um lock único. Esse lock só é usado no instante de um alarme, nunca por pacote.
- **E6**: o botão Parar ou o fechamento da janela cancela o `CancellationTokenSource` e faz `Thread.Join` numa tarefa separada, para não travar a UI. Uma rajada já iniciada termina antes de a thread sair.

## Decisões de implementação

- **Faltas da Regra 1**: por zona, o motor guarda os `id_consumidor` em falta (último código recebido = 1). Datagramas duplicados não inflam a contagem (RST-01). A falta só termina com um pacote 0 do mesmo consumidor; o silêncio não a encerra, então Parar o 5b não restabelece a zona.
- **Abertura e fechamento**: abrem a zona as faltas reportadas na janela T (coluna "Faltas em T") com cluster ≥ N_lim; fecha quando os consumidores ainda em falta (coluna "Casas em falta") ficam abaixo de N_piso.
- **DBSCAN em grade** (células de lado eps/√2): o resultado é o mesmo do DBSCAN clássico, mas uma célula com minPts pontos ou mais já marca todos os seus pontos como núcleo. Sem isso, um apagão de zona inteira (50 mil pontos dentro de um raio eps) faria o algoritmo virar O(n²).
- **Em EM_ALARME**: o cluster é recalculado 1 vez por segundo. Os novos IDs são associados ao evento e o polígono é atualizado, sem emitir 105/1. No restabelecimento, `qtd_pacotes_associados` é o total de casas distintas associadas ao evento.
- **Regra 2**: depois de um 105/2, a lista do consumidor é zerada, e os ciclos dentro de T_osc a partir do alerta não geram outro alerta (seção 2.1.4).
- **id_alarme**: continua entre execuções (`logs/ultimo_id_alarme.txt`), para o Módulo 3 não descartar um alarme novo como duplicata depois de um reinício do motor.
- **Log local** (seção 2.3.3.3): `logs/alarmes_5a.jsonl` tem uma linha por alarme, com o pacote enviado e a lista de `id_consumidor` associados.
- **Perda no socket**: no Linux, é lida do contador `drops` de `/proc/net/udp` (por socket). Em outros sistemas aparece "n/d", e a perda é obtida comparando com os contadores do 5b.

## Roteiros de aceitação (com o Gerador 5b)

Para dispensar o Wireshark, deixe um receptor de teste rodando: o `Monitor3Teste` (`cd ../Monitor3Teste && dotnet run`, mapa das zonas com o polígono) ou `python3 tools/escutar_modulo3.py --porta 3333` (valida o schema). Os dois usam a porta 3333, sem sudo; rode um de cada vez. Na IHM do 5a, use a porta 3333 e clique em Aplicar destino.

- **REQ-5.3**: no 5b, use ZONA_CENTRO, total 300.000, mesma área 0 e Manter evento marcado, e clique em Iniciar (só telemetria normal, nenhum alarme). Com o lote rodando, ponha mesma área 1.000 e código 1 e clique em Aplicar evento: cerca de 5 s depois chega uma rajada 105/1 com código 1 (≈500 casas). Mude para 2.000 e Aplicar evento: não chega novo 105/1, mas "Casas em falta" sobe. Clique em Apagar evento da zona: em cerca de 1 s chega uma rajada 105/1 com código 0 e novo id_alarme. Aplique de novo e clique em Parar: o alarme continua aberto. Repita com código 2: nenhum alarme. Duas zonas: aplique na Leste e depois na Norte; as duas ficam EM_ALARME e apagar uma não fecha a outra.
- **REQ-5.4**: no 5b, use id_consumidor 4502, 3 ciclos e intervalo de 20.000 ms, e clique em Injetar. Chega um 105/2 com frequencia_quedas 3. Uma falta contínua (Alternar estado uma vez, deixando em 1) não gera alerta.
- **REQ-5.5**: com o lote rodando, clique em "Bloquear thread da Regra 2". No gráfico, a curva da Regra 2 vai a zero e as da rede e da Regra 1 não mudam. Depois do bloqueio, a Regra 2 esvazia a fila acumulada, sem descartes. Para ver as threads: `ps -T -p $(pgrep -f Motor5a)`.
- **REQ-5.6**: rode 30.000 pacotes/s por 60 s e depois 50.000 pacotes/s. Compare "Total enviado" no 5b com "Recebidos" no 5a e confira "Descartes na fila" = 0 e "Perda no socket" ≤ 0,1%.
- **REQ-5.9**: troque o IP e a porta do Módulo 3 e clique em Aplicar destino. O próximo alarme sai para o novo destino. Os limiares de p_limiar e K_quedas valem na hora (a coluna N_lim da tabela de zonas acompanha a mudança).
