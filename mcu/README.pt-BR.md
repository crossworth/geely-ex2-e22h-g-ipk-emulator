# MCU YTM32B1ME05

[English](README.md) | **Português (Brasil)**

O Renode executa o firmware FreeRTOS do painel em um Arm Cortex-M33. Você pode
iniciar o firmware e testar os periféricos sem o QEMU nem a imagem da eMMC.

Execute os exemplos na raiz do repositório. Defina `RENODE` com o caminho do
executável do Renode e `MCU_DUMP` com o caminho da pasta do dump da memória
flash, conforme o [guia de configuração](../docs/setup.pt-BR.md).

## Verificar a plataforma

Comece pelo periférico CRC. O teste roda sem interface gráfica e requer apenas
o Renode e os arquivos do repositório.

```sh
./mcu/tests/run.sh crc "$RENODE"
```

Procure a mensagem `IPK completed CRC`. O [script de testes](tests/run.sh)
cria uma máquina para cada caso e verifica se todos terminam na ordem esperada.
Execute o script sem argumentos para listar as suítes e os dados que cada uma exige.

## Iniciar o firmware original

| Arquivo em `$MCU_DUMP` | Tamanho | Conteúdo |
| --- | ---: | --- |
| `ipk_pflash.bin` | 1 MiB | Flash de programa, com o banco A seguido do banco B |
| `ipk_dflash.bin` | 256 KiB | Flash de dados, incluindo as configurações do painel |

```sh
./mcu/tests/run.sh probe "$RENODE" \
  "$MCU_DUMP/ipk_pflash.bin" "$MCU_DUMP/ipk_dflash.bin"
```

O [teste de inicialização](tests/YuntuFirmwareCheck.cs) executa o firmware de cada
banco por 500 ms de tempo virtual e verifica se a CPU chega ao escalonador do
FreeRTOS. O script usa cópias temporárias dos arquivos. Para examinar um único
banco, execute o teste diretamente.

```sh
python3 tools/mcu/probe.py --renode "$RENODE" --dump "$MCU_DUMP" \
  --bank A --duration-ms 500 --require-scheduler
```

Procure a mensagem `Original FreeRTOS scheduler reached`. Se os arquivos tiverem
outros nomes, use `--pflash` e `--dflash` juntos no lugar de `--dump`. O
[script](../tools/mcu/probe.py) também aceita imagens opcionais da NVR e do ID do chip.

## Escolher um teste de regressão

| Suíte | Requisitos | O que verifica |
| --- | --- | --- |
| `rtc` | Renode | Alarmes do RTC, fontes de clock e retomadas sucessivas após a suspensão |
| `dma` | Renode | Transferências, arbitragem, recarga de contadores e interrupções |
| `wake` | Renode e os dois arquivos da flash | Dois ciclos de suspensão, reinício do FreeRTOS e restauração da SPI4 e da luz de fundo |
| `ucom` | Renode e os dois arquivos da flash | Erros de enquadramento na UART, perda de mensagens de heartbeat e recuperação após reset |

Use a [versão do Renode com os patches](../docs/renode.pt-BR.md) nos testes que
dependem de temporização precisa.

### Testes de integração em Python

Para testar só o módulo de SRAM, por exemplo, execute
`python3 -m unittest tools.mcu.test_sram` na raiz do repositório. Os testes usam
`RENODE` ou procuram `renode` no `PATH`. Defina `IPK_TEST_RENODE` para usar outra
versão do Renode nos testes em Python.

Os testes de firmware pulam os casos que exigem dumps até você fornecer as duas imagens.

```sh
export IPK_TEST_PFLASH="$MCU_DUMP/ipk_pflash.bin"
export IPK_TEST_DFLASH="$MCU_DUMP/ipk_dflash.bin"
python3 -m unittest tools.mcu.test_spi_firmware
```

Use `python3 -m unittest discover` para executar toda a suíte em Python. Muitos
casos iniciam um novo processo do Renode. O [teste da SPI do SoC](../tools/test_ecspi.py)
usa o QEMU compilado localmente ou o executável indicado por `IPK_TEST_QEMU`.

## Ampliar o modelo

O script de inicialização carrega os arquivos `IPK*.cs` e `Yuntu*.cs` desta pasta.
O [arquivo da plataforma](ytm32b1me05.repl) mapeia os registradores e define as
conexões de clock, solicitações de DMA, interrupções e pinos. A
[ponte de comunicação](../tools/mcu/session.py) conecta a LINFlexD4 à porta UCOM
do Linux. Com `pair.py --boot-chain`, a ponte também conecta a SPI4 ao SoC.

Para adicionar um periférico, siga o exemplo de [YuntuCRC.cs](YuntuCRC.cs) e dos
[testes em C#](tests/YuntuCRCTests.cs). Configure as conexões do periférico no
arquivo da plataforma e registre o arquivo de teste e o nome do caso em
[run.sh](tests/run.sh). O caso `CRC` chama o comando `machine CheckYuntuCRC` do Monitor.

## Limites da cobertura

A plataforma mapeia os 63 endereços base dos periféricos do
[pacote da Yuntu](https://doc.ytmicro.com/keil/YTMicro.YTM32B1ME0_DFP.1.4.0.pack).
Das 142 interrupções externas com nome, 140 têm uma fonte modelada. Ainda não
sabemos o que dispara `RCU_IRQn`. A entrada `ALIGN_0_IRQn` pode servir apenas
para alinhar a tabela de vetores.

A sequência de medição do clock da STU e as regras de proteção contra escrita
da PPU ainda precisam de confirmação. Algumas transições de clock, rotas de DMA
e temporizações da flash ainda se baseiam em inferências.
