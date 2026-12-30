using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    internal sealed class YuntuCANPair : IDisposable
    {
        internal YuntuCANPair(IMachine machine)
        {
            this.machine = machine;
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            bus = machine.SystemBus;
            nodes = new[] { (YuntuFlexCAN)machine["sysbus.can0"], (YuntuFlexCAN)machine["sysbus.can1"] };
            portE = (YuntuGPIO)machine["sysbus.gpioe"];
            portC = (YuntuGPIO)machine["sysbus.gpioc"];
            bus.WriteDoubleWord(0x4007d0c0, 1); // IPC48
            bus.WriteDoubleWord(0x4007d0d0, 1); // IPC52
            bus.WriteDoubleWord(0x4007c018, 0x1811); // FXOSC
            RunFor(500_000);

            portE.OnGPIO(4, true);
            portC.OnGPIO(6, true);
            Configure(0, 0x40016010, 5); // PE4/PE5
            Configure(1, 0x40014018, 3); // PC6/PC7
            portE.DrivenLowChanged += OnOutputChanged;
            portC.DrivenLowChanged += OnOutputChanged;
            nodes[0].FrameSent += RecordCAN0;
            nodes[1].FrameSent += RecordCAN1;
            RunFor(11 * 2_000); // Eleven recessive bits for bus integration.
            Start();
        }

        internal YuntuFlexCAN this[int node] => nodes[node];
        internal List<(int Node, CANMessageFrame Frame)> Sent { get; } = new List<(int, CANMessageFrame)>();

        internal static ulong Base(int node) => node switch
        {
            0 => 0x40030000,
            1 => 0x40034000,
            _ => throw new ArgumentOutOfRangeException(nameof(node)),
        };

        internal static void RunFor(ulong ns)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));

        internal void Start() => start = machine.ClockSource.CurrentValue.Ticks;

        internal void AdvanceTo(ulong ns)
        {
            var elapsed = Elapsed;
            Expect(ns >= elapsed, $"cannot advance backwards to {ns} ns");
            if(ns > elapsed) RunFor(ns - elapsed);
        }

        internal void Expect(bool condition, string message)
        {
            if(!condition) throw new RecoverableException($"CAN pair at {Elapsed} ns: {message}");
        }

        internal uint State(int node)
        {
            const uint tx = 1u << 6, rx = 1u << 3;
            var status = bus.ReadDoubleWord(Base(node) + 0x20);
            Expect((status & 0xfc06) == 0, $"CAN{node} unexpected ESR1 error bits (0x{status:X8})");
            return status & (tx | rx);
        }

        internal uint Flags(int node) => bus.ReadDoubleWord(Base(node) + 0x30);
        internal uint Errors(int node) => bus.ReadDoubleWord(Base(node) + 0x1c);

        internal void CheckClassic(int node, uint id, byte payload)
        {
            var address = Base(node);
            var control = bus.ReadDoubleWord(address + 0x80);
            var identifier = bus.ReadDoubleWord(address + 0x84);
            var data = bus.ReadDoubleWord(address + 0x88);
            bus.ReadDoubleWord(address + 8); // TIMER unlocks MB0.
            Expect((control & 0xffff0000) == 0x02010000 && identifier == id << 18 && data == (uint)payload << 24,
                $"CAN{node} MB0 expected {id:X3}#{payload:X2}, got CS={control:X8} ID={identifier:X8} DATA={data:X8}");
        }

        internal void Arm(int node, uint id, byte payload)
        {
            var mailbox = Base(node) + 0x90;
            bus.WriteDoubleWord(mailbox + 4, id << 18);
            bus.WriteDoubleWord(mailbox + 8, (uint)payload << 24);
            bus.WriteDoubleWord(mailbox, 0x0c010000); // MB1, standard data frame, DLC 1.
        }

        public void Dispose()
        {
            nodes[0].FrameSent -= RecordCAN0;
            nodes[1].FrameSent -= RecordCAN1;
            portE.DrivenLowChanged -= OnOutputChanged;
            portC.DrivenLowChanged -= OnOutputChanged;
            portE.ReleaseExternalInput(4);
            portC.ReleaseExternalInput(6);
            foreach(var node in nodes) node.SetHostAck(true);
        }

        private ulong Elapsed => machine.ClockSource.CurrentValue.Ticks - start;
        private void RecordCAN0(CANMessageFrame frame) => Sent.Add((0, frame));
        private void RecordCAN1(CANMessageFrame frame) => Sent.Add((1, frame));

        private void Configure(int node, ulong rxMux, uint function)
        {
            const uint halt = 1u << 28, disableSelfReception = 1u << 17, pullUp = 3;
            nodes[node].SetHostAck(false);
            bus.WriteDoubleWord(rxMux, function << 8);
            bus.WriteDoubleWord(rxMux + 4, (function << 8) | pullUp);
            var address = Base(node);
            var frozen = (bus.ReadDoubleWord(address) & ~0x7fu) | disableSelfReception | 1u;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address + 4, 0x01720004); // 500 kbit/s at 16 MHz.
            bus.WriteDoubleWord(address + 0x10, 0); // RXMGMASK
            bus.WriteDoubleWord(address + 0x84, 0);
            bus.WriteDoubleWord(address + 0x80, 4u << 24); // MB0 RX empty
            bus.WriteDoubleWord(address + 0x90, 8u << 24); // MB1 TX inactive
            bus.WriteDoubleWord(address + 0x28, 3); // IMASK1
            bus.WriteDoubleWord(address, frozen & ~halt);
        }

        private void OnOutputChanged(uint _)
        {
            var high = !portE.IsDrivingLow(5) && !portC.IsDrivingLow(7);
            portE.OnGPIO(4, high);
            portC.OnGPIO(6, high);
        }

        private ulong start;
        private readonly IMachine machine;
        private readonly IBusController bus;
        private readonly YuntuFlexCAN[] nodes;
        private readonly YuntuGPIO portE;
        private readonly YuntuGPIO portC;
    }
}
