# BDA Signal Radar

Protótipo leve e minimalista em **C# (.NET 8 WinForms, x64)** dedicado exclusivamente ao diagnóstico de sinal RF/BDA de adaptadores USB de TV Digital (como o **ZT-UB10 Tuner**) no Windows 10/11 — **sem decodificação de vídeo ou áudio**.

## Recursos

- **Grafo BDA mínimo (DirectShowLib)**:
  - Enumera dispositivos em `KSCATEGORY_BDA_NETWORK_TUNER` e seleciona automaticamente o **`ZT-UB10 Tuner`** (com `ComboBox` e atualização manual para trocar de adaptador).
  - Alternância em tempo real entre **`ISDB-T (6 MHz)`** (*Microsoft Generic Network Provider* + `ISDBTerrestrial`) e **`DVB-T Genérico (6 MHz)`** (*Microsoft DVBT Network Provider* + `DVB_Terrestrial`) para testar compatibilidade com drivers legados.
  - Conecta apenas até o filtro de captura seguido de **`Null Renderer`** (com fallback automático para `Sample Grabber` descartando amostras ou `MPEG-2 Demultiplexer` passivo, mantendo zero decodificação A/V).
  - Consulta `ITunerCap.get_SupportedNetworkTypes` para exibir no log quais padrões o driver anuncia suportar.
- **Telemetria em tempo real via `IBDA_SignalStatistics` (polling a cada 200 ms)**:
  - `SignalStrength` (Força normalizada + valor bruto/dBm do driver), `SignalQuality` (Qualidade %), `SignalPresent` e `SignalLocked`.
  - **Peak Hold** (Pico Máximo) de Qualidade e Força na frequência atual, com botão **Zerar Pico**.
- **Interface técnica em Dark Mode com dois modos**:
  - **Modo Radar (Frequência Fixa)**: seletor de canais UHF brasileiros (**CH 14 a 51**, `473.143 kHz` a `695.143 kHz`, passos de `6.000 kHz`), entrada manual em kHz e gráfico de linha dos **últimos 30 segundos** com linhas-guia de Pico Máximo.
  - **Modo Varredura Rápida**: percorre os canais UHF 14 a 51 (~1,5 s por canal), lista os canais com **Pico de Qualidade > 0% ou Lock**, e permite clicar em qualquer linha para abrir diretamente no Modo Radar naquela frequência.
- **Diagnóstico, HRESULT e Exportação**:
  - Console inferior exibindo cada etapa da montagem do grafo BDA e códigos `HRESULT` traduzidos caso o driver recuse algum parâmetro.
  - Exportação do relatório da varredura e do log completo em **JSON** ou **CSV**.

## Requisitos

- Windows 10 ou Windows 11 (x64)
- [.NET 8 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)
- Driver BDA instalado para o adaptador USB (ex.: `ZT-UB10 Tuner`)

## Como compilar e executar

No PowerShell ou Prompt de Comando, dentro da pasta do projeto:

```powershell
dotnet build
dotnet run
```

Para gerar o executável em modo Release (`win-x64`):

```powershell
dotnet build -c Release
```

O binário será gerado em `bin\Release\net8.0-windows\win-x64\BdaSignalRadar.exe`.

## Dica de diagnóstico para o ZT-UB10

1. Conecte o **ZT-UB10 Tuner** na porta USB e abra o aplicativo.
2. Observe no log a linha `[TUNERCAP] NetworkTypes reportados pelo driver`:
   - Se o driver anunciar `DVB-T ({216C62DF-...})` (comum em drivers BDA legados de 2008/Vista), selecione **`DVB-T Genérico (6 MHz)`** no seletor `Provider`.
   - Se anunciar `ISDB-T ({95037F6F-...})`, utilize **`ISDB-T (6 MHz)`**.
3. Use o **Modo Varredura Rápida** para mapear os canais UHF ativos na sua região e clique no canal desejado para posicionar a antena acompanhando a curva de 30s no **Modo Radar**.
