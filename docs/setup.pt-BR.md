# Configurar o emulador

[English](setup.md) | **Português (Brasil)**

Estas instruções são para Macs com Apple silicon. Execute todos os comandos na raiz do repositório.
A configuração padrão usa o bootloader, o kernel, o driver gráfico e o aplicativo originais do painel.

## Compilar o QEMU

Instale as ferramentas de linha de comando do Xcode. Você também precisa do Python 3.11 ou posterior,
Ninja, pkg-config, GLib, Pixman e libfdt. Para gravar as alterações em uma camada separada do dump
da eMMC, o emulador usa `qemu-img` e `qemu-io`. Deixe os dois no `PATH`.

Baixe o [código-fonte do QEMU 10.0.12](https://download.qemu.org/qemu-10.0.12.tar.xz).
Passe o arquivo compactado diretamente ao script. Este exemplo limita a compilação a duas tarefas em paralelo.

```sh
IPK_BUILD_JOBS=2 ./ark1668e/build.sh "$HOME/Downloads/qemu-10.0.12.tar.xz"
```

O script adiciona os [modelos de dispositivos do ARK1668E](../ark1668e/) ao QEMU e gera
`work/ark-qemu/qemu-system-arm`. A versão padrão do QEMU não inclui esses dispositivos.
Se guardar o executável em outra pasta, informe o caminho com `--qemu` ao executar
`pair.py` ou `ark1668e/boot.py`.

Se o script não encontrar o Python, defina `IPK_BUILD_PYTHON` com o caminho do executável.
Para indicar onde está a libfdt, defina `IPK_FDT_PREFIX` com a pasta que contém `include/` e `lib/`.

## Definir os caminhos do firmware

Use seus próprios dumps e guarde os arquivos fora do repositório. A imagem da eMMC e as variáveis
de ambiente do bootloader devem vir do mesmo backup.

| Pasta | Arquivos necessários |
| --- | --- |
| `SOC_DUMP` | `UserData.BIN` e `UserBin/partitions/bootloaderenv.bin` |
| `MCU_DUMP` | `ipk_pflash.bin` (1 MiB) e `ipk_dflash.bin` (256 KiB) |

Copie o [Renode 1.17.1 para macOS ARM64](https://github.com/renode/renode/releases/tag/v1.17.1)
para a pasta Aplicativos. Ajuste os caminhos abaixo e execute os comandos no terminal em que vai iniciar o emulador.

```sh
export SOC_DUMP="$HOME/ipk/emmc"
export MCU_DUMP="$HOME/ipk/mcu"
export RENODE="/Applications/Renode.app/Contents/MacOS/renode"
```

Os scripts procuram o executável primeiro em `--renode`, depois na variável `RENODE` e, por fim,
como `renode` no `PATH`. Se os arquivos da MCU tiverem outros nomes, troque `--mcu-dump "$MCU_DUMP"` por
`--pflash /path/to/program.bin --dflash /path/to/data.bin`.
Para testar periféricos que exigem temporização precisa,
use a [versão do Renode com os patches](renode.pt-BR.md).

## Verificar a primeira inicialização

[Abra a janela do painel](../README.pt-BR.md#iniciar-o-painel) ou faça uma verificação rápida sem janela nem áudio.

```sh
python3 pair.py --dump "$SOC_DUMP" --mcu-dump "$MCU_DUMP" --renode "$RENODE" \
  --boot-chain --slot 2101 --bank A --mali --lcd --headless --mute --seconds 15
```

Procure as mensagens `Welcome to Buildroot` e `[start Display]` no console do Linux.
Quando a UART abrir, o script exibirá `UCOM connected to the original MCU`.
Quando o aplicativo informa a versão, o emulador valida o CRC do quadro e exibe `Linux app version over UCOM`.
Ao encerrar, confira se o resumo da UCOM indica tráfego de bytes nos dois sentidos.

## Escolher o modo de inicialização

| Objetivo | Opções do `pair.py` |
| --- | --- |
| Abrir o painel original | `--boot-chain --mali --lcd --can` |
| Verificar apenas o Linux e a UART | `--boot-chain --headless --mute` (o driver gráfico fica desativado) |
| Usar a outra combinação de firmware testada | Troque `--slot 2101 --bank A` por `--slot 1601 --bank B` |
| Manter as alterações ao sair | Adicione [`--state DIR`](profiles.pt-BR.md) |
| Testar um perfil salvo e descartar as alterações | Adicione [`--read-only-state DIR`](profiles.pt-BR.md) |
| Fixar o brilho do LCD em 65% | Use `--lcd --brightness 65` |
| Gravar áudio estéreo a 48 kHz | Adicione `--audio-output painel.wav` com `--boot-chain`. Use um arquivo novo e omita `--mute` e `--video`. |
| Investigar uma falha na inicialização | Adicione `--soc-log linux.log --mcu-log mcu.log` com nomes de arquivos novos |

O slot seleciona o aplicativo Linux e o banco seleciona a imagem da MCU. As duas escolhas são independentes.

## Executar apenas um processador

- O [`ark1668e/boot.py`](../ark1668e/boot.py) inicia o SoC sem a MCU. Use
  `--dump "$SOC_DUMP" --boot-chain` para executar o SPL e o U-Boot originais.
  Para iniciar diretamente pelo kernel, inclua também `kernel_b.bin` (2101)
  ou `kernel.bin` (1601) em `UserBin/partitions/`.
- O [teste de inicialização da MCU](../mcu/README.pt-BR.md#iniciar-o-firmware-original) executa o FreeRTOS sem a imagem do Linux.

## Ponte gráfica opcional

A [ponte de vídeo e áudio](../bridge/) usa o Zig e o SDK da Arkmicro.
Defina `SDK` com a pasta raiz do SDK. A subpasta `buildroot-external/package/libmali/include/`
deve conter `EGL/egl.h` e `GLES2/gl2.h`.
Para renderizar no Mac com o SoC e a MCU em execução, troque `--mali` por
`--video --sdk "$SDK" --utm /Applications/UTM.app`. O modo padrão com Mali dispensa essas dependências.

Para executar só o aplicativo do painel com um kernel Debian ARM, o [`run.py`](../run.py) usa
o `qemu-system-arm` disponível no `PATH`. Para a versão 2101, extraia a partição do aplicativo
para `$SOC_DUMP/UserBin/partitions/app_b.bin` e o sistema de arquivos raiz para
`$SOC_DUMP/UserBin/files/rootfs_b/`. Para a versão 1601, use `app.bin` e `rootfs/`.
Defina `DEBIAN` com a pasta que contém o pacote do kernel ARM com o nome `linux-image-armmp.deb`
e os pacotes do Mesa para ARMv7 e suas dependências em `graphics/*.deb`.

```sh
python3 run.py --dump "$SOC_DUMP" --sdk "$SDK" --debian "$DEBIAN" --slot 2101 --output cluster.png
```

Para abrir uma janela, troque `--output cluster.png` por `--live`.
Se também quiser usar o VirGL, acrescente `--renderer virgl --utm /Applications/UTM.app`.
