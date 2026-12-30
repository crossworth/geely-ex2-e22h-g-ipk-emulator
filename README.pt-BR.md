# Emulador da IPK do Geely EX2 (E22H-G)

[English](README.md) | **Português (Brasil)**

Rode o painel de instrumentos digital (IPK) do Geely EX2 no Mac com o firmware original.
Simule sinais do veículo, reproduza um trajeto ou grave o áudio do painel sem conectar o Mac ao carro.

![Painel do Geely EX2 no QEMU a 88 km/h em modo Sport, com o piloto automático adaptativo ajustado para 90 km/h](docs/images/geely-ex2-ipk.png)

[Configuração](docs/setup.pt-BR.md) · [Controles do painel](docs/controls.pt-BR.md) · [Perfis](docs/profiles.pt-BR.md) · [Desenvolvimento da MCU](mcu/README.pt-BR.md)

## Como identificar a versão do meu EX2?

Este emulador é para o **E22H-G**, que usa a central multimídia **IHU629G** com **Android 9**.
Tanto o E22H-G quanto o E22H-GP têm versões Pro e Max. Para identificar o seu EX2, procure o modelo
da central e a versão do Android na [tabela de versões e códigos de projeto](https://pedro.dev.br/pt-br/posts/geely-ex2-versoes/#versões-e-códigos-de-projeto).

## Iniciar o painel

Você precisa de um Mac com Apple silicon e dos seus próprios dumps da eMMC e da MCU.
Antes de iniciar pela primeira vez, siga o [guia de configuração](docs/setup.pt-BR.md)
para compilar o QEMU, instalar o Renode e definir os caminhos usados no comando abaixo.

```sh
python3 pair.py --dump "$SOC_DUMP" --mcu-dump "$MCU_DUMP" --renode "$RENODE" \
  --boot-chain --slot 2101 --bank A --mali --lcd --can
```

O painel abre em uma janela de 1920 × 480. A falta de alguns sinais do veículo pode gerar avisos.
Pressione **Ctrl+C** para encerrar. Por padrão, o emulador descarta as gravações ao sair e mantém os dumps originais intactos.

## Simular um trajeto

Abra um segundo terminal na raiz do repositório. Execute `read -r CAN0`, cole o caminho que aparece
após `IPK CAN0 socket` no primeiro terminal e pressione Enter. Em seguida, envie os sinais do veículo.

```sh
python3 control.py "$CAN0" --vehicle-can --period-ms 40 \
  --gear D --speed 73 --battery 74 --range 243 --power 31
```

Com o firmware 2101, o painel mostra a marcha **D**, a velocidade de **76 km/h** e **243 km** de autonomia.
Pressione **Ctrl+C** no segundo terminal para interromper o envio de quadros CAN.

## Como funciona

O [QEMU](ark1668e/) emula o processador ARK1668E e inicia o Linux a partir da imagem da eMMC.
O [Renode](mcu/README.pt-BR.md) executa o firmware FreeRTOS original no microcontrolador YTM32B1ME05.
O [`pair.py`](pair.py) conecta os dois por interfaces virtuais UART e SPI para que o aplicativo do painel responda aos sinais da MCU.

Para conhecer o hardware e o firmware, leia [Por dentro do painel de instrumentos do Geely EX2](https://pedro.dev.br/pt-br/posts/geely-ex2-ipk/).

Os modelos de dispositivos do QEMU mantêm seus respectivos avisos de licença.
Consulte a [GPLv2](ark1668e/COPYING) e a [licença do FlexCAN do Renode](mcu/renode-flexcan.LICENSE).
