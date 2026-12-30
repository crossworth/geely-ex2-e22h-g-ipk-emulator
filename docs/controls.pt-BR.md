# Controles do painel virtual

[English](controls.md) | **Português (Brasil)**

[Inicie o emulador](../README.pt-BR.md) com `--can` e aguarde o painel aparecer. Abra um segundo terminal na pasta raiz do repositório. Execute o comando abaixo, cole o caminho que aparece depois de `IPK CAN0 socket` e pressione Enter.

```sh
read -r CAN0
```

Cada sessão cria novos sockets. A rede CAN0 transporta os sinais do veículo. A CAN1 transporta as mensagens de mídia e telefone da central multimídia.

## Exibir velocidade, autonomia e potência

```sh
python3 control.py "$CAN0" --vehicle-can --period-ms 40 \
  --gear D --speed 73 --battery 74 --range 243 --power 31
```

A MCU processa os sinais antes de o painel exibir os valores. Nas versões 2101/A e 1601/B, o painel indica **76 km/h** quando recebe 73 km/h. Alguns avisos continuam acesos porque este exemplo envia apenas parte dos sinais do veículo.

Pressione **Ctrl+C** no segundo terminal para interromper o envio dos quadros CAN. O emulador continua em execução. Quando um sinal para de chegar, o firmware aguarda um intervalo antes de invalidá-lo. Interrompa o envio anterior antes de testar outro cenário.

| O que testar | Como alterar o comando acima |
| --- | --- |
| Frenagem regenerativa | Troque `--power 31` por `--power -12` |
| Bateria fraca | Use `--battery 8 --range 16` |
| Pisca-alerta | Adicione `--turn both --blink-turn` |
| Leitura de velocidade indisponível | Use `--speed unknown` |

## Sincronizar os comandos com a MCU

Por padrão, o `control.py` usa o relógio do Mac. A seta alterna a cada 500 ms,
independentemente do intervalo de envio dos quadros. Se a simulação estiver lenta,
inicie o `pair.py` com `--can --trace-can drive-can` e use o log da CAN0 como relógio.

```sh
python3 control.py "$CAN0" --vehicle-can --gear P --speed 0 --turn both \
  --blink-turn --can-clock drive-can/can0.log
```

O controle aguarda a primeira marca de tempo, pausa se a MCU parar de transmitir
e descarta os intervalos vencidos. Use uma pasta nova para cada sessão.

## Navegar pelo painel

Para manter o veículo em P (Park) a 0 km/h, envie estes dois quadros CAN. O primeiro define a marcha e o segundo, a velocidade.

```sh
python3 control.py "$CAN0" --period-ms 40 \
  --can-frame '165#0001000000000000' --can-frame '125#0000000000000000'
```

Em um terceiro terminal, defina `CAN0` com o mesmo caminho. Use `ok` para fechar um aviso e depois `right` ou `left` para mudar de página. Cada comando equivale a pressionar e soltar um botão.

```sh
python3 control.py "$CAN0" --key ok
python3 control.py "$CAN0" --key right
```

Após uma inicialização a frio, você pode ajustar o relógio do painel para a hora local do Mac.

```sh
python3 control.py "$CAN0" --clock "$(date +%Y-%m-%dT%H:%M:%S)"
```

## Ajustar o brilho do painel

Por padrão, a MCU controla o brilho. Para fixá-lo, acrescente `--brightness` com um
valor de 0 a 100 ao comando `pair.py --lcd`. Omita essa opção no teste CAN abaixo.

Envie juntos o estado das luzes externas e o ajuste de brilho da central multimídia.

```sh
python3 control.py "$CAN0" --period-ms 40 \
  --can-frame '1F0#0008000000000000' --can-frame '2A4#0000000048000000'
```

Esse comando seleciona o nível 9. Para usar o nível 1, troque o segundo quadro por `2A4#0000000008000000`.
Para usar o brilho diurno, troque o primeiro quadro por `1F0#0000000000000000`.

## Reproduzir um trajeto

Primeiro, interrompa o envio de quadros periódicos. Defina `VHAL_LOG` com o caminho de um arquivo `main_log` ou `sys_log` do Android da central IHU629G que contenha lotes de `GetMcuData`. O exemplo reproduz 16 segundos a partir do primeiro lote.

```sh
python3 replay.py "$CAN0" "$VHAL_LOG" --seconds 16
```

Use `--skip` para indicar quantos segundos pular no início. A reprodução segue os horários registrados no log e ignora os IDs que o próprio painel transmite.

## Reiniciar a MCU

O reset de alimentação (power-on reset) limpa a SRAM e zera o relógio. Antes de reiniciar, aguarde o fim de qualquer gravação na memória flash. Execute `read -r GPIO`, cole o caminho indicado por `IPK GPIO socket` e pressione Enter. Em seguida, solicite a reinicialização.

```sh
python3 control.py "$GPIO" --mcu-reset por
```

Para encerrar a sessão inteira, pressione **Ctrl+C** no terminal em que `pair.py` está em execução. Para consultar outras opções, como portas, recarga e CAN FD, execute `python3 control.py --help`.
