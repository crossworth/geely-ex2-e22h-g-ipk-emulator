using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.UART;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuLINFlexDTimingTests
    {
        public static void CheckYuntuLINFlexDConsecutivePinFrames(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint rxFifo8N1 = 0x223, errors = 0x181;
            const int frameBits = 10;
            const ulong overlap = 9_950; // 50 ns after the second start and 50 ns before the first FIFO write.
            var bus = machine.SystemBus;
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            var receiver = (YuntuLINFlexD)machine["sysbus.socUart"];

            gpio.OnGPIO(14, true);
            bus.WriteDoubleWord(PC14, ALT5);
            bus.WriteDoubleWord(Clock4, 1);
            ConfigureReceiver(bus, rxFifo8N1);
            RunFor(1_000);
            Expect(receiver.BaudRate == 1_000_000 && FifoCount() == 0 && gpio.IsExternalHigh(14),
                "LINFlexD4 starts at 1 Mbaud with PC14 idle high and an empty RX FIFO");
            CheckBurst(new byte[] { 0, 0 }, bit => bit * 990, 10_000);
            CheckBurst(new byte[] { 0, 0xff }, bit => bit * 990, 10_000, gateDuringOverlap: true);
            CheckResetDuringOverlap();
            CheckEarlyEdge();

            YuntuLINFlexDTests.SetUpSoCUart(machine);
            YuntuLINFlexDTests.ConfigureFormat(bus, rxFifo8N1, integerBaud: 65, fractionalBaud: 2);
            // At 115,200 baud the second start arrives at 86,806 ns, before the 1042-cycle receiver finishes.
            const ulong baud = 115_200;
            CheckBurst(new byte[] { 0, 0xff, 0x55, 0xaa, 0x81, 0x7e, 0xc3, 0x3c },
                bit => (bit * TimeInterval.TicksPerSecond + baud - 1) / baud, 86_834);
            Console.WriteLine("LINFlexD4 receives consecutive PC14 frames across overlapping stop and start bits");
            Environment.ExitCode = 0;

            uint FifoCount() => (bus.ReadDoubleWord(LIN4 + UARTControl) >> 10) & 7;

            void ScheduleBurst(byte[] bytes, Func<ulong, ulong> edgeTime)
            {
                // Schedule the sender independently of the receiver's stop-bit deadlines.
                var high = true;
                for(var i = 0; i < bytes.Length; i++)
                {
                    var word = (bytes[i] << 1) | (1 << 9);
                    for(var bit = 0; bit < frameBits; bit++)
                    {
                        var level = (word & (1 << bit)) != 0;
                        if(level == high) continue;
                        var delay = edgeTime((ulong)(i * frameBits + bit));
                        if(delay == 0) gpio.OnGPIO(14, level);
                        else machine.ScheduleAction(TimeInterval.FromNanoseconds(delay), _ => gpio.OnGPIO(14, level));
                        high = level;
                    }
                }
            }

            void CheckBurst(byte[] bytes, Func<ulong, ulong> edgeTime, ulong frameDuration, bool gateDuringOverlap = false)
            {
                ScheduleBurst(bytes, edgeTime);
                var elapsed = 0UL;
                if(gateDuringOverlap)
                {
                    const ulong pause = 250;
                    RunFor(overlap);
                    bus.WriteDoubleWord(Clock4, 0);
                    RunFor(pause);
                    bus.WriteDoubleWord(Clock4, 1);
                    elapsed = overlap + pause;
                    frameDuration += pause;
                }
                for(var i = 0; i < bytes.Length; i++)
                {
                    var end = edgeTime((ulong)(i * frameBits)) + frameDuration;
                    RunFor(end - elapsed - 1);
                    Expect(FifoCount() == i % 2, $"PC14 byte {i} reached the FIFO before {end} ns");
                    RunFor(1);
                    var status = bus.ReadDoubleWord(LIN4 + UARTStatus);
                    Expect(FifoCount() == i % 2 + 1 && (status & errors) == 0 && !receiver.IRQ.IsSet,
                        $"PC14 byte {i} must reach the FIFO at {end} ns, count={FifoCount()}, UARTSR=0x{status:x}");
                    if(i % 2 == 1)
                    {
                        Expect(bus.ReadByte(LIN4 + RXData) == bytes[i - 1] && bus.ReadByte(LIN4 + RXData) == bytes[i],
                            $"PC14 bytes {i - 1} and {i} must arrive in order");
                    }
                    elapsed = end;
                }
            }

            void CheckResetDuringOverlap()
            {
                // The remaining 0xff waveform has no falling edge to start a fresh frame after SWREN.
                ScheduleBurst(new byte[] { 0, 0xff }, bit => bit * 990);
                RunFor(overlap);
                bus.WriteDoubleWord(Clock4, 3);
                bus.WriteDoubleWord(Clock4, 1);
                Expect(bus.ReadDoubleWord(LIN4 + UARTControl) == 0 && !receiver.IRQ.IsSet,
                    "SWREN must clear UARTCR before LINFlexD4 is configured again");
                ConfigureReceiver(bus, rxFifo8N1);
                RunFor(10_000);
                Expect(FifoCount() == 0 && (bus.ReadDoubleWord(LIN4 + UARTStatus) & errors) == 0 && !receiver.IRQ.IsSet,
                    "SWREN must cancel both the pending FIFO write and the next PC14 reception");
            }

            void CheckEarlyEdge()
            {
                // Two high votes accept the stop bit. A fall before the last vote sets the noise flag.
                const uint noise = 1;
                gpio.OnGPIO(14, false);
                RunFor(9_000);
                gpio.OnGPIO(14, true);
                RunFor(550);
                gpio.OnGPIO(14, false);
                RunFor(9_000);
                gpio.OnGPIO(14, true);
                RunFor(1_500);
                Expect(FifoCount() == 1 && (bus.ReadDoubleWord(LIN4 + UARTStatus) & errors) == noise &&
                    bus.ReadByte(LIN4 + RXData) == 0, "A PC14 fall before the final stop vote must not start a second frame");
            }
        }

        public static void CheckYuntuLINFlexDSamplingFromPullUp(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint pullUp = 3, rxFlag = 4, ready = rxFlag | 0x200, errors = 0x181;
            var bus = machine.SystemBus;
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            var receiver = (YuntuLINFlexD)machine["sysbus.socUart"];

            CheckFirstDrive(ALT5, expectByte: false);
            CheckFirstDrive(ALT5 | pullUp, expectByte: true);
            Console.WriteLine("LINFlexD4 accepts the first falling edge from the PC14 pull-up");
            Environment.ExitCode = 0;

            void CheckFirstDrive(uint pinControl, bool expectByte)
            {
                bus.WriteDoubleWord(Clock4, 3);
                gpio.ReleaseExternalInput(14);
                bus.WriteDoubleWord(PC14, pinControl);
                bus.WriteDoubleWord(Clock4, 1);
                bus.WriteDoubleWord(LIN4, 0x81);
                bus.WriteDoubleWord(LIN4 + IntegerBaud, 3); // 48 MHz / (16 x 3) = 1 Mbaud.
                bus.WriteDoubleWord(LIN4 + UARTControl, 0x23); // UART, 8N1, RX enabled.
                bus.WriteDoubleWord(LIN4, 0x80);
                bus.WriteDoubleWord(LIN4 + InterruptEnable, rxFlag);
                if(receiver.BaudRate != 1_000_000 || bus.ReadDoubleWord(PC14) != pinControl)
                {
                    throw new RecoverableException("LINFlexD4 requires PC14 ALT5 and a 1 Mbaud receiver");
                }
                RunFor(1_000);
                CheckStatus(false, "idle");

                // 0x00 keeps the line low for the entire start bit and payload.
                // No subsequent falling edge can rescue a missed start.
                gpio.OnGPIO(14, false);
                RunFor(9_000);
                gpio.OnGPIO(14, true);
                RunFor(999);
                CheckStatus(false, "before the end of the stop bit");
                RunFor(1);
                CheckStatus(expectByte, "at the end of the stop bit");
                if(expectByte && bus.ReadByte(LIN4 + RXData) != 0)
                {
                    throw new RecoverableException("PC14 must deliver the first 0x00 byte after reset");
                }

                void CheckStatus(bool received, string phase)
                {
                    var flags = bus.ReadDoubleWord(LIN4 + UARTStatus) & (ready | errors);
                    if(flags != (received ? ready : 0) || receiver.IRQ.IsSet != received)
                    {
                        throw new RecoverableException($"PC14 PCTRL=0x{pinControl:x} {phase}: RX flags=0x{flags:x}, IRQ={receiver.IRQ.IsSet}");
                    }
                }
            }
        }

        public static void CheckYuntuLINFlexDGuestReceiveReads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint entry = 0x20001000, fifoEmpty = 4, fifoNotEmpty = 0x10, countMask = 7u << 10;
            const byte data = 0xa5;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var receiver = (YuntuLINFlexD)machine["sysbus.socUart"];
            cpu.IsHalted = true;
            bus.WriteDoubleWord(PC14, ALT5);
            bus.WriteDoubleWord(Clock4, 1);
            ConfigureReceiver(bus, 0x223); // UART, 8N1, RX FIFO.
            receiver.WriteChar(data);
            RunFor(10_000);
            Expect((bus.ReadDoubleWord(LIN4 + UARTControl) & countMask) == 1u << 10 && !receiver.IRQ.IsSet,
                "LIN4 receives one FIFO byte without a buffer-mode interrupt");

            // At 10 MIPS the first load follows 24 instructions. Each subsequent load is 200 ns later.
            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{LIN4 & 0xffff}
movt r0, #{LIN4 >> 16}
.rept 21
nop
.endr
ldr.n r1, [r0, #{UARTStatus}]
nop
ldr.n r2, [r0, #{UARTControl}]
nop
ldrb r3, [r0, #{RXData}]
nop
ldrh.n r4, [r0, #{UARTStatus}]
nop
ldr.n r5, [r0, #{UARTControl}]
wfi
b .");
            cpu.PerformanceInMips = 10;
            cpu.SP = 0x20003000;
            cpu.PC = entry | 1;
            var reads = new List<(ulong Time, ulong Register)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            T RecordRead<T>(T value, long offset)
            {
                reads.Add((machine.ClockSource.CurrentValue.Ticks - start, (ulong)offset));
                return value;
            }

            bus.SetHookAfterPeripheralRead<uint>(receiver, RecordRead);
            bus.SetHookAfterPeripheralRead<ushort>(receiver, RecordRead);
            bus.SetHookAfterPeripheralRead<byte>(receiver, RecordRead);
            try
            {
                cpu.IsHalted = false;
                RunFor(5_000);
            }
            finally
            {
                cpu.IsHalted = true;
                bus.SetHookAfterPeripheralRead<byte>(receiver, null);
                bus.SetHookAfterPeripheralRead<ushort>(receiver, null);
                bus.SetHookAfterPeripheralRead<uint>(receiver, null);
            }

            Expect(reads.Count == 5 && reads[0] == (2_400UL, UARTStatus) && reads[1] == (2_600UL, UARTControl)
                && reads[2] == (2_800UL, RXData) && reads[3] == (3_000UL, UARTStatus) && reads[4] == (3_200UL, UARTControl),
                $"LIN4 guest reads must sample UARTSR, UARTCR, BDRM, UARTSR and UARTCR at 2400..3200 ns, got {string.Join(", ", reads)}");
            Expect((cpu.GetRegister(1).RawValue & (fifoEmpty | fifoNotEmpty)) == fifoNotEmpty
                && (cpu.GetRegister(2).RawValue & countMask) == 1u << 10, "the guest sees one byte before reading BDRM");
            Expect(cpu.GetRegister(3).RawValue == data, "the guest receives the last byte intact");
            Expect((cpu.GetRegister(4).RawValue & (fifoEmpty | fifoNotEmpty)) == fifoEmpty
                && (cpu.GetRegister(5).RawValue & countMask) == 0 && !receiver.IRQ.IsSet,
                "the guest sees an empty FIFO after BDRM without raising the buffer-mode IRQ");
            Console.WriteLine("LINFlexD4 guest reads track the last RX FIFO byte");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLINFlexDReceiveDisconnect(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong lineStatus = 0x08;
            const uint busy = 1u << 7, rxFlag = 4;
            var bus = machine.SystemBus;
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            var receiver = (YuntuLINFlexD)machine["sysbus.socUart"];
            CheckDisconnect(viaPin: true);
            CheckDisconnect(viaPin: false);
            Console.WriteLine("LINFlexD4 discards a frame interrupted by PC14 disconnection");
            Environment.ExitCode = 0;

            void CheckDisconnect(bool viaPin)
            {
                var source = viaPin ? "PC14" : "WriteChar";
                bus.WriteDoubleWord(Clock4, 3);
                gpio.OnGPIO(14, true);
                bus.WriteDoubleWord(PC14, ALT5);
                bus.WriteDoubleWord(Clock4, 1);
                ConfigureReceiver(bus, 0x23);
                Expect(receiver.BaudRate == 1_000_000, "LINFlexD4 runs at 1 Mbaud");

                // 0xf8 is low for the start bit and three data bits, then high through stop.
                if(viaPin) gpio.OnGPIO(14, false);
                else receiver.WriteChar(0xf8);
                RunFor(3_000);
                Expect((bus.ReadDoubleWord(LIN4 + lineStatus) & busy) != 0, $"{source} started the first frame");
                bus.WriteDoubleWord(PC14, 0);
                RunFor(1_000);
                if(viaPin) gpio.OnGPIO(14, true);
                RunFor(1_000);
                bus.WriteDoubleWord(PC14, ALT5);
                RunFor(5_000);
                Expect(!receiver.IRQ.IsSet && (bus.ReadDoubleWord(LIN4 + UARTStatus) & rxFlag) == 0,
                    $"{source} must discard a frame disconnected from 3 to 5 us");

                if(viaPin) gpio.OnGPIO(14, false);
                else receiver.WriteChar(0xfe);
                RunFor(2_000);
                if(viaPin) gpio.OnGPIO(14, true);
                RunFor(7_999);
                Expect(!receiver.IRQ.IsSet, $"{source} must wait for the next stop bit");
                RunFor(1);
                Expect(receiver.IRQ.IsSet && (bus.ReadDoubleWord(LIN4 + UARTStatus) & rxFlag) != 0 &&
                    bus.ReadByte(LIN4 + RXData) == 0xfe, $"{source} accepts the next complete frame after reconnection");
            }
        }

        public static void CheckYuntuLINFlexDQueuedReceiveReset(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint clockEnable = 1, reset = 2, rxFlag = 4;
            const ulong frameTime = 10_000;
            var bus = machine.SystemBus;
            var debug = (YuntuLINFlexD)machine["sysbus.debugUart"];
            var soc = (YuntuLINFlexD)machine["sysbus.socUart"];
            bus.WriteDoubleWord(PC8, 2u << 8);
            bus.WriteDoubleWord(PC14, ALT5);
            bus.WriteDoubleWord(Clock1, clockEnable);
            bus.WriteDoubleWord(Clock4, clockEnable);
            Configure(LIN1);
            Configure(LIN4);
            Expect(debug.BaudRate == 1_000_000 && soc.BaudRate == debug.BaudRate, "both receivers run at 1 Mbaud");

            // LINFlexD1's timer precedes LINFlexD4's in the platform. Its IRQ resets the second
            // receiver after both expiries have been queued but before the second is delivered.
            var resetAtDeadline = false;
            debug.IRQ.AddStateChangedHook(ResetPeer);
            try
            {
                debug.WriteChar(0x71);
                soc.WriteChar(0xa5);
                RunFor(frameTime - 1);
                Expect(!resetAtDeadline && !soc.IRQ.IsSet, "neither receive frame completes early");
                RunFor(1);
                Expect(resetAtDeadline, "the debug UART interrupted at the shared deadline");
                ExpectPending();
                RunFor(frameTime - 1);
                ExpectPending();
                RunFor(1);
                Expect(soc.IRQ.IsSet && (bus.ReadDoubleWord(LIN4 + UARTStatus) & rxFlag) != 0,
                    "the replacement raises its own RX interrupt at ten microseconds");
                Expect(bus.ReadByte(LIN4 + RXData) == 0x5a, "the replacement byte reaches the buffer intact");
            }
            finally
            {
                debug.IRQ.RemoveStateChangedHook(ResetPeer);
            }
            Console.WriteLine("LINFlexD reset discards an already queued receive completion");
            Environment.ExitCode = 0;

            void Configure(ulong address)
            {
                bus.WriteDoubleWord(address, 0x81);
                bus.WriteDoubleWord(address + IntegerBaud, 3); // 48 MHz / (16 * 3).
                bus.WriteDoubleWord(address + UARTControl, 0x33); // Buffered UART, eight data bits.
                bus.WriteDoubleWord(address + InterruptEnable, rxFlag);
                bus.WriteDoubleWord(address, 0x80);
            }

            void ResetPeer(bool asserted)
            {
                if(!asserted) return;
                Expect(!soc.IRQ.IsSet && (bus.ReadDoubleWord(LIN4 + UARTStatus) & rxFlag) == 0,
                    "LINFlexD1 completes before LINFlexD4");
                bus.WriteDoubleWord(Clock4, clockEnable | reset);
                bus.WriteDoubleWord(Clock4, clockEnable);
                Configure(LIN4);
                soc.WriteChar(0x5a);
                resetAtDeadline = true;
            }

            void ExpectPending() => Expect(!soc.IRQ.IsSet && (bus.ReadDoubleWord(LIN4 + UARTStatus) & rxFlag) == 0,
                "the old RX expiry cannot complete the replacement byte");
        }

        public static void CheckYuntuLINFlexDTimeoutReceivePhase(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint timeout = 1u << 3, ready = 1u << 2, receiver8N1 = 0x23;
            const uint resetOnComplete = 1u << 19, monitorIdle = 1u << 31, frameBits = 10;
            const ulong clock = 120_000_000, cyclesPerBit = 16 * 65 + 2;
            var bus = machine.SystemBus;
            var uart = YuntuLINFlexDTests.SetUpSoCUart(machine);

            // At the UCOM divisor, the stop bit ends at 86,833 1/3 ns. Round only the combined deadline.
            Check(0, 11);
            Check(monitorIdle, 13);
            Console.WriteLine("LINFlexD4 preserves the stop-bit phase when DTU restarts the receive timeout");
            Environment.ExitCode = 0;

            ulong Deadline(uint bits) => (bits * cyclesPerBit * TimeInterval.TicksPerSecond + clock - 1) / clock;

            void Check(uint mode, uint preset)
            {
                YuntuLINFlexDTests.ConfigureFormat(bus, receiver8N1 | resetOnComplete | mode, integerBaud: 65, fractionalBaud: 2);
                bus.WriteDoubleWord(LIN4 + TimeoutPreset, preset);
                bus.WriteDoubleWord(LIN4 + InterruptEnable, timeout);
                var end = Deadline(frameBits);
                var expiry = Deadline(frameBits + preset);
                uart.WriteChar(0x41);
                RunFor(end - 1);
                Expect((bus.ReadDoubleWord(LIN4 + UARTStatus) & ready) == 0, "DRF stays clear until the stop bit ends");
                RunFor(1);
                Expect((bus.ReadDoubleWord(LIN4 + UARTStatus) & ready) != 0 && bus.ReadByte(LIN4 + RXData) == 0x41,
                    "DTU receives a complete byte at the fractional stop-bit deadline");
                RunFor(expiry - end - 1);
                Expect(!uart.IRQ.IsSet && (bus.ReadDoubleWord(LIN4 + UARTStatus) & timeout) == 0,
                    $"MIS={mode >> 31}: TO must stay clear one ns before {expiry} ns");
                RunFor(1);
                Expect(uart.IRQ.IsSet && (bus.ReadDoubleWord(LIN4 + UARTStatus) & timeout) != 0,
                    $"MIS={mode >> 31}: TO and IRQ must rise at {expiry} ns");
            }
        }

        public static void CheckYuntuLINFlexDTimeoutRearm(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint timeout = 1u << 3;
            var bus = machine.SystemBus;
            var port = (YuntuLINFlexD)machine["sysbus.socUart"];
            bus.WriteDoubleWord(Clock4, 1);
            bus.WriteDoubleWord(PC14, ALT5);
            bus.WriteDoubleWord(PC15, ALT5);
            bus.WriteDoubleWord(LIN4, 0x81);
            bus.WriteDoubleWord(LIN4 + IntegerBaud, 3); // 48 MHz / (16 x 3) = 1 Mbaud.
            bus.WriteDoubleWord(LIN4 + TimeoutPreset, 10);
            bus.WriteDoubleWord(LIN4 + UARTControl, 0x33); // UART, 8N1, TX and RX enabled.
            bus.WriteDoubleWord(LIN4, 0x80);
            bus.WriteDoubleWord(LIN4 + InterruptEnable, timeout);

            // The stop bit ends when Renode has queued both TX and the old ten-bit timeout.
            var rearmed = false;
            port.CharReceived += Rearm;
            try
            {
                bus.WriteByte(LIN4 + TXData, 0x41);
                RunFor(9_999);
                CheckTimeout(false, "before the stop bit ends");
                if(rearmed) throw new RecoverableException("TX completed before ten bit periods");
                RunFor(1);
                if(!rearmed) throw new RecoverableException("TX did not rearm UARTPTO at 10 us");
                CheckTimeout(false, "after replacing the queued timeout");
                RunFor(11_999);
                CheckTimeout(false, "one nanosecond before the replacement timeout");
                RunFor(1);
                CheckTimeout(true, "at the replacement deadline");
            }
            finally
            {
                port.CharReceived -= Rearm;
            }
            Console.WriteLine("LINFlexD4 rejects a queued timeout after UARTPTO rearm");
            Environment.ExitCode = 0;

            void Rearm(byte value)
            {
                CheckTimeout(false, "inside TX completion before rearming UARTPTO");
                bus.WriteDoubleWord(LIN4 + TimeoutPreset, 12);
                rearmed = true;
            }

            void CheckTimeout(bool expected, string phase)
            {
                var flag = (bus.ReadDoubleWord(LIN4 + UARTStatus) & timeout) != 0;
                if(flag != expected || port.IRQ.IsSet != expected)
                {
                    throw new RecoverableException($"LINFlexD4 {phase}: TO={flag}, IRQ={port.IRQ.IsSet}, expected {expected}");
                }
            }
        }

        public static void CheckYuntuLINFlexDQueuedTransmitSample(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong requests = 0x30;
            const ulong halfBit = 25_000;
            const uint bitError = 1u << 13, header = 1u << 8, clockEnable = 1, reset = 2;
            var bus = machine.SystemBus;
            var first = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var second = (YuntuLINFlexD)machine["sysbus.socUart"];
            var restarted = false;
            var earlyIRQ = false;

            // Both RX pins stay recessive while the transmitters drive a dominant break.
            ((YuntuGPIO)machine["sysbus.gpioa"]).OnGPIO(2, true);
            ((YuntuGPIO)machine["sysbus.gpioc"]).OnGPIO(14, true);
            bus.WriteDoubleWord(PA2, 6u << 8);
            bus.WriteDoubleWord(PA3, 6u << 8);
            bus.WriteDoubleWord(PC14, ALT5);
            bus.WriteDoubleWord(PC15, ALT5);
            first.IRQ.AddStateChangedHook(RestartSecond);
            try
            {
                StartBreak(LIN0, Clock0);
                StartBreak(LIN4, Clock4);
                RunFor(halfBit);
                Expect(restarted && !earlyIRQ, "LIN0 must interrupt before the queued LIN4 sample");
                CheckPending();
                RunFor(halfBit - 1);
                CheckPending();
                RunFor(1);
                Expect(second.IRQ.IsSet && bus.ReadDoubleWord(LIN4 + ErrorStatus) == bitError,
                    "the replacement LIN4 break must report BEF exactly half a bit after restart");
            }
            finally
            {
                first.IRQ.RemoveStateChangedHook(RestartSecond);
            }
            Console.WriteLine("LIN4 samples the replacement break at its own half-bit deadline");
            Environment.ExitCode = 0;

            void StartBreak(ulong address, ulong clock)
            {
                bus.WriteDoubleWord(clock, clockEnable);
                bus.WriteDoubleWord(address, 0x311);
                bus.WriteDoubleWord(address + IntegerBaud, 150); // 48 MHz / 16 / 150 = 20 kbaud.
                bus.WriteDoubleWord(address + InterruptEnable, bitError);
                bus.WriteDoubleWord(address, 0x310);
                bus.WriteDoubleWord(address + requests, header);
            }

            void RestartSecond(bool asserted)
            {
                if(!asserted || restarted) return;
                restarted = true;
                earlyIRQ = second.IRQ.IsSet;
                bus.WriteDoubleWord(Clock4, clockEnable | reset);
                StartBreak(LIN4, Clock4);
            }

            void CheckPending() => Expect(!second.IRQ.IsSet && bus.ReadDoubleWord(LIN4 + ErrorStatus) == 0,
                "the old LIN4 sample must not report a bit error in the replacement break");
        }

        public static void CheckYuntuLINFlexDQueuedOutputCompare(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong timerStatus = 0x18, outputCompare = 0x1c;
            const ulong bitTime = 50_000;
            const uint ocf = 1u << 14;
            const ushort compareEnabled = 0x700;
            var bus = machine.SystemBus;
            var first = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var second = (YuntuLINFlexD)machine["sysbus.socUart"];

            // LIN0's IRQ rewrites LIN4.OC2 after both matches have been queued for the same tick.
            var rewritten = false;
            first.IRQ.AddStateChangedHook(RewriteCompare);
            try
            {
                StartCompare(LIN0, Clock0);
                StartCompare(LIN4, Clock4);
                RunFor(3 * bitTime - 1);
                if(rewritten) throw new RecoverableException("LIN0 matched before three bit periods");
                CheckCompare(2, false);
                RunFor(1);
                if(!rewritten) throw new RecoverableException("LIN0 did not reprogram LIN4 at the shared deadline");
                CheckCompare(3, false);
                RunFor(4 * bitTime - 1);
                CheckCompare(6, false);
                RunFor(1);
                CheckCompare(7, true);
            }
            finally
            {
                first.IRQ.RemoveStateChangedHook(RewriteCompare);
            }
            Console.WriteLine("LIN4 preserves CNT across a queued output compare rewrite");
            Environment.ExitCode = 0;

            void StartCompare(ulong address, ulong clock)
            {
                bus.WriteDoubleWord(clock, 1);
                bus.WriteDoubleWord(address, 0x91); // LIN master in Initialization mode uses OC2 only.
                bus.WriteDoubleWord(address + IntegerBaud, 150); // 48 MHz / (16 x 150) = 20 kbaud.
                bus.WriteDoubleWord(address + InterruptEnable, ocf);
                bus.WriteWord(address + timerStatus, 0x600);
                bus.WriteWord(address + outputCompare, 3 << 8);
                bus.WriteWord(address + timerStatus, compareEnabled);
            }

            void RewriteCompare(bool asserted)
            {
                if(!asserted) return;
                CheckCompare(3, false);
                bus.WriteByte(LIN4 + outputCompare + 1, 7);
                rewritten = true;
            }

            void CheckCompare(uint count, bool matched)
            {
                var timer = bus.ReadWord(LIN4 + timerStatus);
                var flag = (bus.ReadDoubleWord(LIN4 + ErrorStatus) & ocf) != 0;
                if(timer != (compareEnabled | count) || flag != matched || second.IRQ.IsSet != matched)
                {
                    throw new RecoverableException($"LIN4 expected CNT={count}, match={matched}, got LINTCSR=0x{timer:x}, OCF={flag}, IRQ={second.IRQ.IsSet}");
                }
            }
        }

        public static void CheckYuntuLINFlexDQueuedDominantTimeout(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint stuckAtZero = 1u << 15;
            const ulong bitTime = 1_000, initialWindow = 100 * bitTime, repeatWindow = 87 * bitTime;
            var bus = machine.SystemBus;
            var first = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var second = (YuntuLINFlexD)machine["sysbus.socUart"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var gpioC = (YuntuGPIO)machine["sysbus.gpioc"];
            gpioA.OnGPIO(2, true);
            gpioC.OnGPIO(14, true);
            bus.WriteDoubleWord(PA2, 6u << 8);
            bus.WriteDoubleWord(PC14, ALT5);
            Configure(LIN0, Clock0);
            Configure(LIN4, Clock4);
            Expect(first.BaudRate == 1_000_000 && second.BaudRate == first.BaudRate, "both LIN channels use 1 Mbaud");

            // LIN0 interrupts after both timers expire but before LIN4 receives its queued callback.
            var restarted = false;
            first.IRQ.AddStateChangedHook(RestartDominantInterval);
            try
            {
                gpioA.OnGPIO(2, false);
                gpioC.OnGPIO(14, false);
                RunFor(initialWindow - 1);
                Expect(!restarted && !first.IRQ.IsSet, "LIN0 waits for 100 dominant bits");
                CheckSecond(false, "the original LIN4 window is still pending");
                RunFor(1);
                Expect(restarted && (bus.ReadDoubleWord(LIN0 + ErrorStatus) & stuckAtZero) != 0,
                    "LIN0 reports SZF at the shared deadline");
                CheckSecond(false, "the queued timeout must not fault the new LIN4 interval");
                RunFor(initialWindow - 1);
                CheckSecond(false, "the new LIN4 interval waits a full 100 bits");
                RunFor(1);
                CheckSecond(true, "the new LIN4 interval reports SZF after 100 dominant bits");
                bus.WriteDoubleWord(LIN4 + ErrorStatus, stuckAtZero);
                RunFor(repeatWindow - 1);
                CheckSecond(false, "the repeated LIN4 timeout waits 87 more bits");
                RunFor(1);
                CheckSecond(true, "LIN4 reports SZF again after 87 more bits");
            }
            finally
            {
                first.IRQ.RemoveStateChangedHook(RestartDominantInterval);
            }
            Console.WriteLine("LIN4 waits 100 dominant bits after a new falling edge at the previous deadline");
            Environment.ExitCode = 0;

            void Configure(ulong address, ulong clock)
            {
                bus.WriteDoubleWord(clock, 1);
                bus.WriteDoubleWord(address, 0x91);
                bus.WriteDoubleWord(address + IntegerBaud, 3); // 48 MHz / (16 * 3).
                bus.WriteDoubleWord(address + InterruptEnable, stuckAtZero);
                bus.WriteDoubleWord(address, 0x90);
            }

            void RestartDominantInterval(bool asserted)
            {
                if(!asserted || restarted) return;
                CheckSecond(false, "LIN0 must interrupt before the LIN4 timeout");
                gpioC.OnGPIO(14, true);
                gpioC.OnGPIO(14, false);
                restarted = true;
            }

            void CheckSecond(bool expected, string message)
                => Expect(second.IRQ.IsSet == expected &&
                    ((bus.ReadDoubleWord(LIN4 + ErrorStatus) & stuckAtZero) != 0) == expected, message);
        }

        private const ulong LIN0 = 0x4001b000, LIN1 = 0x4001c000, LIN4 = 0x4001f000;
        private const ulong IPC = 0x4007d000, Clock0 = IPC + 4 * 27, Clock1 = IPC + 4 * 28, Clock4 = IPC + 4 * 31;
        private const ulong PA2 = 0x40012008, PA3 = 0x4001200c, PC8 = 0x40014020, PC14 = 0x40014038, PC15 = 0x4001403c;
        private const uint ALT5 = 5u << 8;
        private const ulong InterruptEnable = 4, ErrorStatus = 0xc, UARTControl = 0x10, UARTStatus = 0x14;
        private const ulong IntegerBaud = 0x28, TXData = 0x38, RXData = 0x3c, TimeoutPreset = 0x90;

        private static void ConfigureReceiver(IBusController bus, uint control)
        {
            bus.WriteDoubleWord(LIN4, 0x81);
            bus.WriteDoubleWord(LIN4 + IntegerBaud, 3); // 48 MHz / (16 x 3) = 1 Mbaud.
            bus.WriteDoubleWord(LIN4 + UARTControl, control);
            bus.WriteDoubleWord(LIN4 + InterruptEnable, 4); // DRIE.
            bus.WriteDoubleWord(LIN4, 0x80);
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void Expect(bool condition, string message)
        {
            if(!condition) throw new RecoverableException(message);
        }
    }
}
