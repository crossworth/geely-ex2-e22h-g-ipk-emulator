using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFlexCANResetTests
    {
        public static void CheckYuntuCANBusReset(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong resetAt = 20_000;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];

            ConfigureReplay(bus);
            SendFrame(bus);
            can.QueueReplayFrame("123#A5");
            can.QueueReplayFrame("456#5A");
            RunFor(resetAt);
            Expect((bus.ReadDoubleWord(CAN0 + ESR1) & Transmitting) != 0, "CAN0 is transmitting alongside the replay peer");

            ResetController(bus, CAN0Clock);
            // The surviving peer keeps transmitting. Use the next SOF as an externally observable wake event.
            bus.WriteDoubleWord(CAN0 + Mailbox, 8u << 24);
            EnterDoze(bus);
            Expect((bus.ReadDoubleWord(CAN0) & LowPower) != 0 && !can.WakeUp.IsSet, "CAN0 entered Doze after IPC reset");
            RunFor(NextStart - resetAt - 1);
            Expect((bus.ReadDoubleWord(CAN0 + ESR1) & WakeFlag) == 0 && !can.WakeUp.IsSet,
                "Reset of one transmitter cannot start the next replay before the peer finishes intermission");
            RunFor(1);
            Expect((bus.ReadDoubleWord(CAN0 + ESR1) & WakeFlag) != 0 && can.WakeUp.IsSet,
                "The next queued peer frame wakes CAN0 at the first free SOF");
            Expect((bus.ReadDoubleWord(CAN0 + Flags) & 1) == 0, "The interrupted local transmission cannot publish a completion");
            Console.WriteLine("CAN0 reset preserves the shared replay intermission");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCANTxPowerLoss(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint mask = CAN0 + 0x28, txMux = CAN0RxMux + 4;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var sent = new List<CANMessageFrame>();
            can.SetHostAck(true);
            ConfigureReplay(bus);
            bus.WriteDoubleWord(mask, 1);
            can.FrameSent += sent.Add;
            try
            {
                SendFrame(bus);
                RunFor(20_000);
                Expect(port.IsDrivingLow(5) && (bus.ReadDoubleWord(CAN0 + ESR1) & Transmitting) != 0,
                    "PE5 drives a dominant identifier bit before power loss");
                rcu.RequestPowerOnReset();
                RunFor(1);
                ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
                Expect(rcu.WasPowerOnReset && bus.ReadDoubleWord(txMux) == 0 && !port.IsDrivingLow(5) && !port.IsDrivingHigh(5),
                    "POR restores PE5 to ALT0 and releases the transmitter");
                Expect(bus.ReadDoubleWord(mask) == 0 && !can.Mailbox0To15.IsSet, "POR clears the CAN0 mailbox interrupt mask");

                // Reuse MB0 before the abandoned frame's EOF so stale callbacks overlap the new TX.
                ConfigureReplay(bus);
                Expect(port.IsDrivingHigh(5), "PE5 returns to recessive after bus integration");
                bus.WriteDoubleWord(mask, 1);
                SendFrame(bus, 0x5a);
                RunFor(BitTime);
                Expect(port.IsDrivingLow(5), "The replacement frame starts at the first arbitration slot");
                RunFor(FrameTime - 1);
                Expect(sent.Count == 0 && bus.ReadDoubleWord(CAN0 + Flags) == 0 && !can.Mailbox0To15.IsSet,
                    "The abandoned EOF cannot complete the replacement frame");
                RunFor(1);
                Expect(sent.Count == 1 && sent[0].Id == 0x123 && sent[0].Data.Length == 1 && sent[0].Data[0] == 0x5a,
                    "Only the replacement payload reaches the peer at its own EOF");
                Expect(port.IsDrivingHigh(5) && bus.ReadDoubleWord(CAN0 + Flags) == 1 && can.Mailbox0To15.IsSet,
                    "PE5 is recessive and the replacement raises the MB0 interrupt");
                bus.WriteDoubleWord(CAN0 + Flags, 1);
                RunFor(NextStart);
                Expect(sent.Count == 1 && bus.ReadDoubleWord(CAN0 + Flags) == 0 && !can.Mailbox0To15.IsSet,
                    "No pre-reset transmission retries after intermission");
            }
            finally
            {
                can.FrameSent -= sent.Add;
            }
            Console.WriteLine("CAN0 power loss releases PE5 and cancels the interrupted transmission");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCANIntermission(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            can.SetHostAck(true);
            ConfigureReplay(bus);

            var sent = 0;
            can.FrameSent += ResetAtEOF;
            try
            {
                SendFrame(bus);
                can.QueueReplayFrame("456#5A");
                RunFor(FirstEOF - 1);
                Expect(sent == 0, "The local frame is pending one nanosecond before EOF");
                RunFor(1);
            }
            finally
            {
                can.FrameSent -= ResetAtEOF;
            }
            Expect(sent == 1 && bus.ReadDoubleWord(CAN0 + Control) == 0, "FrameSent resets CAN0 at 110 us");
            Equal(0, bus.ReadDoubleWord(CAN0 + Flags), "The old completion cannot restore IFLAG after reset");

            // The waiting peer's SOF is observable through self wake even after CAN0 resets.
            EnterDoze(bus);
            Expect((bus.ReadDoubleWord(CAN0) & LowPower) != 0 && !can.WakeUp.IsSet, "CAN0 enters Doze after reset");
            RunFor(NextStart - FirstEOF - 1);
            Expect((bus.ReadDoubleWord(CAN0 + ESR1) & WakeFlag) == 0 && !can.WakeUp.IsSet,
                "Reset at EOF cannot shorten the three-bit intermission");
            RunFor(1);
            Expect((bus.ReadDoubleWord(CAN0 + ESR1) & WakeFlag) != 0 && can.WakeUp.IsSet,
                "The queued peer wakes CAN0 at 116 us");
            Console.WriteLine("CAN0 reset at EOF preserves the three-bit intermission");
            Environment.ExitCode = 0;

            void ResetAtEOF(CANMessageFrame _)
            {
                sent++;
                ResetController(bus, CAN0Clock);
            }
        }

        public static void CheckYuntuCANSharedClock(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong gateAt = 20_000, resumeAt = 40_000;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            can.SetHostAck(true);
            ConfigureReplay(bus);

            var sent = 0;
            CANMessageFrame completed = null;
            can.FrameSent += RecordFrame;
            try
            {
                SendFrame(bus);
                can.QueueReplayFrame("123#A5");
                RunFor(gateAt);
                Equal(Transmitting, bus.ReadDoubleWord(CAN0 + ESR1) & Transmitting, "CAN0 shares the peer's frame before CLKEN drops");
                bus.WriteDoubleWord(CAN0Clock, 0);
                RunFor(resumeAt - gateAt);
                bus.WriteDoubleWord(CAN0Clock, 1);
                RunFor(NextStart - resumeAt - 1);
                Equal(0, bus.ReadDoubleWord(CAN0 + ESR1) & Transmitting, "The retained TX waits through the peer's intermission");
                Expect(sent == 0 && (bus.ReadDoubleWord(CAN0 + Flags) & 1) == 0, "The peer's EOF cannot complete the interrupted local frame");
                RunFor(1);
                Equal(Transmitting, bus.ReadDoubleWord(CAN0 + ESR1) & Transmitting, "The retained TX retries at 116 us");
                RunFor(FrameTime - 1);
                Expect(sent == 0 && (bus.ReadDoubleWord(CAN0 + Flags) & 1) == 0, "The retry needs a full frame after SOF");
                RunFor(1);
                Expect(sent == 1 && (bus.ReadDoubleWord(CAN0 + Flags) & 1) != 0, "The retry completes at 224 us");
                Equal(0x123, completed.Id, "The retry retains the frame identifier");
                Expect(completed.Data.Length == 1 && completed.Data[0] == 0xa5, "The retry retains the one-byte payload");
                bus.WriteDoubleWord(CAN0 + Flags, 1);
                RunFor(NextStart);
                Expect(sent == 1 && (bus.ReadDoubleWord(CAN0 + Flags) & 1) == 0, "The retry completes only once");
            }
            finally
            {
                can.FrameSent -= RecordFrame;
            }
            Console.WriteLine("CAN0 clock gate preserves the shared replay intermission and retries once");
            Environment.ExitCode = 0;

            void RecordFrame(CANMessageFrame frame)
            {
                sent++;
                completed = frame;
            }
        }

        public static void CheckYuntuCANLoopbackReset(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint timer = 8, mask = 0x28, loopback = 1u << 12;
            const uint initialTimer = 0x2000, replacementTimer = 0x4000;
            var bus = machine.SystemBus;
            var irq0 = ((YuntuFlexCAN)machine["sysbus.can0"]).Mailbox0To15;
            var irq1 = ((YuntuFlexCAN)machine["sysbus.can1"]).Mailbox0To15;
            uint replacement = 0;

            StartFXOSC(bus);
            StartFrame(CAN0, initialTimer);
            StartFrame(CAN1, initialTimer);
            irq0.AddStateChangedHook(OnCAN0);
            irq1.AddStateChangedHook(OnCAN1);
            try
            {
                RunFor(FrameTime - 1);
                Expect(replacement == 0, "Loopback completed before the first EOF");
                Expect((bus.ReadDoubleWord(CAN0 + ESR1) & bus.ReadDoubleWord(CAN1 + ESR1) & Transmitting) != 0,
                    "Both original loopback frames must have ESR1.TX set one nanosecond before EOF");
                RunFor(1);
            }
            finally
            {
                irq0.RemoveStateChangedHook(OnCAN0);
                irq1.RemoveStateChangedHook(OnCAN1);
            }
            Expect(replacement != 0, "Neither controller signalled loopback EOF");

            RunFor(FrameTime - 1);
            Expect((bus.ReadDoubleWord(replacement + Flags) & 1) == 0,
                "The old loopback expiry advanced the replacement frame before its EOF");
            RunFor(1);
            Expect((bus.ReadDoubleWord(replacement + Flags) & 1) != 0,
                "The replacement frame did not complete at its own EOF");
            Equal(replacementTimer + 2, bus.ReadDoubleWord(replacement + Mailbox) & 0xffff,
                "The replacement must capture TIMER after two bits");
            Console.WriteLine("FlexCAN loopback reset preserves the replacement timestamp and EOF");
            Environment.ExitCode = 0;

            // Whichever EOF runs first resets and rearms the controller whose callback is still queued.
            void OnCAN0(bool asserted) => RestartPeer(asserted, CAN1);
            void OnCAN1(bool asserted) => RestartPeer(asserted, CAN0);

            void RestartPeer(bool asserted, uint peer)
            {
                if(!asserted || replacement != 0) return;
                replacement = peer;
                StartFrame(peer, replacementTimer);
            }

            void StartFrame(uint address, uint timerValue)
            {
                ResetController(bus, address == CAN0 ? CAN0Clock : CAN1Clock);
                var frozen = bus.ReadDoubleWord(address);
                bus.WriteDoubleWord(address + Control, 0x01320004 | loopback); // 500 kbit/s from FXOSC at 16 MHz.
                bus.WriteDoubleWord(address + mask, 1);
                StageFrame(bus, address, 0xa5);
                bus.WriteDoubleWord(address + timer, timerValue);
                bus.WriteDoubleWord(address, frozen & ~Halt);
                bus.WriteDoubleWord(address + Mailbox, TxData);
            }
        }

        public static void CheckYuntuCANFIFOReset(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint output = CAN0 + Mailbox, control2 = CAN0 + 0x34, memoryControl = CAN0 + 0xae0;
            const uint destination = 0x20001600;
            const uint fifoEnable = 1u << 29, dmaEnable = 1u << 15, available = 1u << 5;
            const uint configWrites = 1u << 29, hostInjection = 1u << 15, correctable = 1u << 16;
            const uint frameId = 0x321, lastWord = 12;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            StartFXOSC(bus);
            bus.WriteDoubleWord(CAN0RxMux, 5u << 8); // PE4 CAN0_RX
            bus.WriteDoubleWord(DMAClock, 1);
            bus.WriteByte(DMA + 0x40, 54); // CAN0 RX FIFO on channel 0.

            CheckRead(lastByteOnly: false);
            CheckRead(lastByteOnly: true);
            Console.WriteLine("CAN0 legacy FIFO survives reset and refill during DMA");
            Environment.ExitCode = 0;

            void CheckRead(bool lastByteOnly)
            {
                const uint canary = 0x5ac37e00;
                var corrections = 0u;
                ResetAndConfigure();
                bus.WriteDoubleWord(control2, bus.ReadDoubleWord(control2) | configWrites);
                bus.WriteDoubleWord(memoryControl, 0); // Unlock MECR.
                bus.WriteDoubleWord(CAN0 + 0xae4, lastWord);
                bus.WriteDoubleWord(CAN0 + 0xae8, 1u << 24);
                bus.WriteDoubleWord(memoryControl, hostInjection | correctable);
                bus.WriteDoubleWord(CAN0, bus.ReadDoubleWord(CAN0) & ~Halt);

                bus.WriteDoubleWord(Descriptor, output + lastWord + (lastByteOnly ? 3u : 0u));
                bus.WriteDoubleWord(Descriptor + 4, lastByteOnly ? 0u : 0x02020000u);
                bus.WriteDoubleWord(Descriptor + 8, lastByteOnly ? 1u : 4u);
                bus.WriteDoubleWord(Descriptor + 0x10, destination);
                bus.WriteDoubleWord(Descriptor + 0x14, 0x00010000);
                bus.WriteDoubleWord(Descriptor + 0x1c, 0x00010008); // Disable requests after each read.
                bus.WriteDoubleWord(destination, canary);
                can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { 0, 0, 0, 0, 0xa1, 2, 3, 4 }));
                Equal(1, bus.ReadDoubleWord(DMA + 0x1c) & 1, "original FIFO request");
                can.CorrectableMemoryError.AddStateChangedHook(ResetOnCorrection);
                try
                {
                    bus.WriteDoubleWord(DMA + 0x18, 1);
                }
                finally
                {
                    can.CorrectableMemoryError.RemoveStateChangedHook(ResetOnCorrection);
                }

                Equal(1, corrections, "the original read reports one ECC correction");
                Equal(lastByteOnly ? canary | 0xa1u : 0xa1020304u, bus.ReadDoubleWord(destination), "original corrected data");
                Equal(available, bus.ReadDoubleWord(CAN0 + Flags) & available, "the old read cannot consume the replacement");
                Equal(1, bus.ReadDoubleWord(DMA + 0x1c) & 1, "replacement DMA request remains asserted");
                bus.WriteDoubleWord(DMA + 0x18, 1);
                Equal(lastByteOnly ? canary | 0xb5u : 0xb5060708u, bus.ReadDoubleWord(destination), "replacement data");
                Equal(0, bus.ReadDoubleWord(CAN0 + Flags) & available, "the second read empties the FIFO");
                Equal(0, bus.ReadDoubleWord(DMA + 0x1c) & 1, "the second read clears the DMA request");

                void ResetOnCorrection(bool high)
                {
                    if(!high) return;
                    corrections++;
                    ResetAndConfigure();
                    bus.WriteDoubleWord(CAN0, bus.ReadDoubleWord(CAN0) & ~Halt);
                    can.OnFrameReceived(new CANMessageFrame(frameId, new byte[] { 0, 0, 0, 0, 0xb5, 6, 7, 8 }));
                    Equal(available, bus.ReadDoubleWord(CAN0 + Flags) & available, "CAN0 accepted a new frame after reset");
                }
            }

            void ResetAndConfigure()
            {
                ResetController(bus, CAN0Clock);
                bus.WriteDoubleWord(CAN0, bus.ReadDoubleWord(CAN0) | fifoEnable | dmaEnable);
                bus.WriteDoubleWord(CAN0 + 0xe0, frameId << 19);
                bus.WriteDoubleWord(CAN0 + 0x48, uint.MaxValue);
            }
        }

        public static void CheckYuntuCANWakeMux(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const int pin = 4, wakeIRQ = 80;
            const uint pinBit = 1u << pin, gpioPullUp = 0x103, canPullUp = 0x503, fallingDMA = 2;
            const uint portInput = 0x40011410, portFlags = 0x4001141c, pinConfig = 0x40011490;
            const uint gpioClock = 0x4007d044, portClock = 0x4007d058;
            const uint muxValue = 0x20000500, portERequest = 53;
            const uint nvicOffset = 4 * (wakeIRQ / 32), wakeBit = 1u << (wakeIRQ % 32);
            const uint pending = 0xe000e200 + nvicOffset, clearPending = 0xe000e280 + nvicOffset;
            var bus = machine.SystemBus;
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];

            StartFXOSC(bus);
            bus.WriteDoubleWord(gpioClock, 1);
            bus.WriteDoubleWord(portClock, 1);
            bus.WriteDoubleWord(DMAClock, 1);
            bus.WriteDoubleWord(CAN0Clock, 1);
            bus.WriteDoubleWord(CAN0RxMux, gpioPullUp);
            Expect((bus.ReadDoubleWord(portInput) & pinBit) != 0, "PE4 starts high on the GPIO pull-up");
            EnterDoze(bus);
            bus.WriteDoubleWord(clearPending, wakeBit);

            // One falling edge copies the ALT5 configuration from SRAM into PCTRLE.PCR4.
            bus.WriteDoubleWord(muxValue, canPullUp);
            bus.WriteDoubleWord(DMA + 0x40, portERequest);
            bus.WriteDoubleWord(Descriptor, muxValue);
            bus.WriteDoubleWord(Descriptor + 4, 0x02020000);
            bus.WriteDoubleWord(Descriptor + 8, sizeof(uint));
            bus.WriteDoubleWord(Descriptor + 0x10, CAN0RxMux);
            bus.WriteDoubleWord(Descriptor + 0x14, 0x10004);
            bus.WriteDoubleWord(Descriptor + 0x1c, 0x10008);
            bus.WriteDoubleWord(DMA + 0x18, 1);
            bus.WriteDoubleWord(pinConfig, fallingDMA);
            port.OnGPIO(pin, false);
            Expect((bus.ReadDoubleWord(portFlags) & pinBit) != 0 && (bus.ReadDoubleWord(DMA + 0x24) & 1) != 0,
                "GPIOE request 53 completes the remux transfer on DMA channel 0");
            Expect(bus.ReadDoubleWord(CAN0RxMux) == canPullUp && (bus.ReadDoubleWord(portInput) & pinBit) == 0,
                "DMA selects CAN0 RX while PE4 is already low");
            Expect((bus.ReadDoubleWord(CAN0 + ESR1) & WakeFlag) == 0 && !can.WakeUp.IsSet &&
                (bus.ReadDoubleWord(pending) & wakeBit) == 0 && (bus.ReadDoubleWord(CAN0) & Doze) != 0,
                "CAN0 cannot wake on the GPIO edge that selected its RX pad");

            port.ReleaseExternalInput(pin);
            Expect((bus.ReadDoubleWord(portInput) & pinBit) != 0 && (bus.ReadDoubleWord(CAN0 + ESR1) & WakeFlag) == 0,
                "PE4 returns to recessive without waking CAN0");
            port.OnGPIO(pin, false);
            Expect((bus.ReadDoubleWord(CAN0 + ESR1) & WakeFlag) != 0 && can.WakeUp.IsSet &&
                (bus.ReadDoubleWord(pending) & wakeBit) != 0 && (bus.ReadDoubleWord(CAN0) & Doze) == 0,
                "the next falling edge wakes CAN0 through IRQ80");
            Expect(bus.ReadDoubleWord(CAN0 + Flags) == 0, "a bare RX edge does not deliver a CAN frame");
            port.ReleaseExternalInput(pin);
            bus.WriteDoubleWord(CAN0 + ESR1, WakeFlag);
            bus.WriteDoubleWord(clearPending, wakeBit);
            Expect((bus.ReadDoubleWord(CAN0 + ESR1) & WakeFlag) == 0 && !can.WakeUp.IsSet &&
                (bus.ReadDoubleWord(pending) & wakeBit) == 0, "WAKINT and IRQ80 acknowledge independently");
            Console.WriteLine("CAN0 wakes only on the PE4 falling edge after DMA selects ALT5");
            Environment.ExitCode = 0;
        }

        private static void ConfigureReplay(IBusController bus)
        {
            const uint alt5 = 5u << 8, disable = 1u << 31, disableSelfReception = 1u << 17;
            const uint peripheralClock = 1u << 13, timing = 0x05320004; // Fast bus at 48 MHz, prescaler 6 and 16 Tq per bit.
            bus.WriteDoubleWord(CAN0Clock, 1);
            bus.WriteDoubleWord(CAN0RxMux, alt5);
            bus.WriteDoubleWord(CAN0RxMux + 4, alt5);
            var frozen = bus.ReadDoubleWord(CAN0) | disableSelfReception;
            bus.WriteDoubleWord(CAN0, frozen | disable);
            bus.WriteDoubleWord(CAN0 + Control, peripheralClock);
            bus.WriteDoubleWord(CAN0, frozen);
            bus.WriteDoubleWord(CAN0 + Control, timing | peripheralClock);
            bus.WriteDoubleWord(CAN0, frozen & ~Halt);
            RunFor(11 * BitTime);
        }

        private static void SendFrame(IBusController bus, byte payload = 0xa5)
        {
            StageFrame(bus, CAN0, payload);
            bus.WriteDoubleWord(CAN0 + Mailbox, TxData);
        }

        private static void StartFXOSC(IBusController bus)
        {
            bus.WriteDoubleWord(0x4007c018, 0x1811);
            RunFor(500_000);
        }

        private static void ResetController(IBusController bus, uint clock)
        {
            bus.WriteDoubleWord(clock, 3); // CLKEN | SWREN
            bus.WriteDoubleWord(clock, 1);
        }

        private static void EnterDoze(IBusController bus)
        {
            const uint selfWake = 1u << 22, wakeMask = 1u << 26;
            var normal = (bus.ReadDoubleWord(CAN0) & ~Halt) | selfWake | wakeMask;
            bus.WriteDoubleWord(CAN0, normal);
            bus.WriteDoubleWord(CAN0, normal | Doze);
        }

        private static void StageFrame(IBusController bus, uint address, byte payload)
        {
            bus.WriteDoubleWord(address + Mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(address + Mailbox + 8, (uint)payload << 24);
        }

        private static void RunFor(ulong ns)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));

        private static void Expect(bool condition, string message)
        {
            if(!condition) throw new RecoverableException(message);
        }

        private static void Equal(uint expected, uint actual, string description)
            => Expect(expected == actual, $"{description}: expected 0x{expected:x}, got 0x{actual:x}");

        private const uint CAN0 = 0x40030000, CAN1 = 0x40034000, CAN0RxMux = 0x40016010;
        private const uint CAN0Clock = 0x4007d0c0, CAN1Clock = 0x4007d0d0, DMAClock = 0x4007d020;
        private const uint DMA = 0x40008000, Descriptor = DMA + 0x400;
        private const uint Control = 4, ESR1 = 0x20, Flags = 0x30, Mailbox = 0x80;
        private const uint Halt = 1u << 28, LowPower = 1u << 20, Doze = 1u << 18, Transmitting = 1u << 6, WakeFlag = 1;
        private const uint TxData = 0x0c010000; // MB0 TX DATA, DLC 1.
        private const ulong BitTime = 2_000, FrameTime = 54 * BitTime; // 123#A5 through EOF at 500 kbit/s.
        private const ulong FirstEOF = BitTime + FrameTime, NextStart = FirstEOF + 3 * BitTime;
    }
}
