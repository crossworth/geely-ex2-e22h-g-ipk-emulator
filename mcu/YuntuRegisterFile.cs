using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Miscellaneous;

namespace Antmicro.Renode.Peripherals.Memory
{
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public sealed class YuntuRegisterFile : IDoubleWordPeripheral, IKnownSize, IDisposable
    {
        public YuntuRegisterFile(IMachine machine, YuntuResetController resetController)
        {
            this.machine = machine;
            this.resetController = resetController;
            machine.MachineReset += OnMachineReset;
        }

        public long Size => registers.Length * sizeof(uint);

        public uint ReadDoubleWord(long offset) => registers[offset / sizeof(uint)];
        public void WriteDoubleWord(long offset, uint value) => registers[offset / sizeof(uint)] = value;

        // Warm resets leave the retention domain powered.
        public void Reset() { }

        public void Dispose() => machine.MachineReset -= OnMachineReset;

        private void OnMachineReset(IMachine _)
        {
            if(resetController.WasPowerOnReset)
            {
                Array.Clear(registers, 0, registers.Length);
            }
        }

        private readonly IMachine machine;
        private readonly YuntuResetController resetController;
        private readonly uint[] registers = new uint[8];
    }
}
