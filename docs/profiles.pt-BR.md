# Perfis salvos

[English](profiles.md) | **Português (Brasil)**

O aplicativo Linux fica em um **slot** da eMMC. A MCU inicia a partir de um
**banco** da PFlash. A seleção entre A e B é independente em cada caso.

Execute os exemplos na raiz do repositório depois de definir `SOC_DUMP`,
`MCU_DUMP` e `RENODE` conforme o [guia de configuração](setup.pt-BR.md).

## Manter ou descartar alterações

Por padrão, o `pair.py` descarta as gravações ao encerrar. Use `--state DIR`
para salvar no perfil as alterações da eMMC em uma camada separada, as cópias
graváveis da PFlash e da DFlash e a seleção do banco de partida da MCU.
O emulador acessa os dumps originais somente para leitura.

- Abra o perfil em um processo por vez. Mantenha o dump da eMMC no mesmo
  lugar e use o mesmo firmware, o mesmo slot inicial e as mesmas opções de
  inicialização.
- Nas próximas partidas, omita `--bank` para usar o banco salvo no perfil.
  Se indicar um banco com `--bank`, a escolha vale só para aquela sessão.
- Para voltar a um estado anterior, feche o emulador e reabra um perfil que
  já funcionava. Para recomeçar a partir dos dumps, use uma pasta nova.
  Ao fazer um backup, feche o emulador e copie o perfil inteiro.

## Testar um perfil salvo

Crie um perfil na primeira execução. Feche o emulador com **Ctrl+C** antes da segunda.

```sh
mkdir -p work
python3 pair.py --dump "$SOC_DUMP" --mcu-dump "$MCU_DUMP" --renode "$RENODE" \
  --boot-chain --slot 2101 --bank A --mali --lcd --can --state work/drive

python3 pair.py --dump "$SOC_DUMP" --mcu-dump "$MCU_DUMP" --renode "$RENODE" \
  --boot-chain --slot 2101 --mali --lcd --can --read-only-state work/drive
```

Na segunda execução, o emulador grava em uma camada temporária sobre a eMMC
salva e em cópias dos arquivos da MCU. Ao encerrar, descarta essas alterações.
Para voltar a salvar, use `--state`. Use apenas uma das duas opções por vez.
