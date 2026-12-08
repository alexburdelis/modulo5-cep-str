# Módulo 5: Gerador de Eventos (5b) e Motor CEP (5a)

Trabalho da disciplina Sistemas em Tempo Real (UFU/FEELT), Grupo A.

| Pasta | O que é |
|---|---|
| `codigo/Gerador5b/` | Gerador de telemetria URI 105/0 por UDP (lote de apagão, ruído e teste de oscilação). |
| `codigo/Motor5a/` | Motor CEP: recebe a telemetria, aplica a Regra 1 (volume/área com DBSCAN) e a Regra 2 (oscilação) e envia os alarmes 105/1 e 105/2 ao Módulo 3. |
| `codigo/Motor5a.Testes/` | Testes automatizados (xUnit) do Motor 5a: limiar dinâmico, DBSCAN, fecho convexo, validação do 105/0, fila compartilhada, despacho dos alarmes e Regras 1 e 2. |
| `docs/TR-05_Modulo5.pdf` / `.docx` | Documento TR-05 com os requisitos e a modelagem. |

Os dois programas são em C# / .NET 8 com Avalonia. Para compilar e rodar, veja o README de cada pasta:

```bash
cd codigo/Motor5a && dotnet run -c Release
cd codigo/Gerador5b && dotnet run -c Release
```

Para rodar os testes:

```bash
cd codigo/Motor5a.Testes && dotnet test
```
