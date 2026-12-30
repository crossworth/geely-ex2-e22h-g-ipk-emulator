# Compilar o Renode para a MCU

[English](renode.md) | **Português (Brasil)**

A versão padrão do Renode já inicia o painel. Para testar a gravação da flash,
a temporização das instruções e a depuração do Cortex-M, use a versão do Renode
com os patches. O script aplica os [patches da MCU](../mcu/renode/) a uma
cópia separada do aplicativo.

## Pré-requisitos

Use um Mac com Apple silicon, CMake, Ninja, o SDK do .NET 11 e as ferramentas
de linha de comando do Xcode. Baixe as versões abaixo e mantenha compactados
os dois arquivos de código-fonte.

| Componente | Versão |
| --- | --- |
| [Renode portátil para macOS ARM64](https://github.com/renode/renode/releases/tag/v1.17.1) | 1.17.1, de 23 de novembro de 2026 ([`e91f8232b`](https://github.com/renode/renode/tree/e91f8232b77f0b73d8f0804da6d2b231be4af046)) |
| [Renode Infrastructure](https://github.com/renode/renode-infrastructure/archive/137582ff0564c25f0bf3ea24870018c87a66f88c.tar.gz) | `137582ff` |
| [TLib](https://github.com/antmicro/tlib/archive/c04522a9c886ba743c77a86b0c879103a2ef46d0.tar.gz) | `c04522a9` |

## Compilar e verificar

Execute os comandos na raiz do repositório. Ajuste os caminhos conforme a
pasta onde salvou os arquivos.

```sh
./mcu/renode/build.sh /Applications/Renode.app \
  "$HOME/Downloads/renode-infrastructure-137582ff0564c25f0bf3ea24870018c87a66f88c.tar.gz" \
  "$HOME/Downloads/tlib-c04522a9c886ba743c77a86b0c879103a2ef46d0.tar.gz" \
  "$PWD/work/Renode.app"
```

O script confere se a `Infrastructure.dll` original corresponde à versão
esperada, aplica os patches na ordem correta e compila o tradutor ARM-M com
duas tarefas em paralelo. Escolha um caminho de saída que ainda não exista
para preservar as instalações atuais.

```sh
export RENODE="$PWD/work/Renode.app/Contents/MacOS/renode"
./mcu/tests/run.sh crc "$RENODE"
```

Confira se aparece `IPK completed CRC`. Passe `--renode "$RENODE"` ao `pair.py`
ou ao [teste de inicialização da MCU](../mcu/README.pt-BR.md#iniciar-o-firmware-original).
Ao detectar o tradutor com os patches, o lançador mostra `flash_write_traps=1`.
