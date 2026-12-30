using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuINTMTests
    {
        public static void CheckYuntuINTM(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var fixture = new MonitorFixture(machine);
            fixture.CheckRegisters();
            fixture.CheckLatency();
            fixture.CheckClockGate();
            fixture.CheckPeripheralReset();
            fixture.CheckAcknowledgementPulse();
            fixture.CheckSlowBusCycles();
            fixture.CheckCoincidentRearm(machine);
            fixture.CheckCoincidentThresholdChange(machine, changeClockDivider: false);
            fixture.CheckCoincidentThresholdChange(machine, changeClockDivider: true);
            fixture.CheckGuestAcknowledgement(machine, threshold: 300);
            fixture.CheckGuestAcknowledgement(machine, threshold: 200);
            fixture.CheckGuestThresholdRearm(machine);
            fixture.CheckGuestGateFault(machine);
            Console.WriteLine("IPK INTM checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuINTMGuestFirstDeadline(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20001000, entry = vectors + 0x100, marker = 0x20000000;
            const uint clockControl = 0x4007d1c4, intm = 0x40071000, monitor0 = intm + 0x10;
            const uint pcuInterruptEnable = 0x4007e008, vdd = 1u << 3, pcuIRQ = 20, enableChannel = 1u << 31;
            const uint before = 0x5a, after = 0xa5;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var pcu = (IGPIOReceiver)machine["sysbus.pcu"];
            var overflowIRQ = ((YuntuINTM)machine["sysbus.intm"]).IRQ;
            cpu.IsHalted = true;
            bus.WriteDoubleWord(clockControl, 1);
            bus.WriteDoubleWord(monitor0, enableChannel | pcuIRQ);
            bus.WriteDoubleWord(monitor0 + 4, 11); // Twelve SLOW_BUS_CLK cycles at 24 MHz take 500 ns.
            bus.WriteDoubleWord(intm, 1);
            pcu.OnGPIO(3, true);
            pcu.OnGPIO(3, false);
            bus.WriteDoubleWord(marker, before);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            // Unmask IRQ20 at 400 ns. Only SRAM loads sample IRQ158's effect at 700 and 1100 ns.
            cpu.AssembleBlock(entry, $@"
movw r0, #{pcuInterruptEnable & 0xffff}
movt r0, #{pcuInterruptEnable >> 16}
movs r1, #{vdd}
ldr r2, ={marker}
str.n r1, [r0]
nop
nop
ldr.n r3, [r2]
nop
nop
nop
ldr.n r4, [r2]
wfi
b .");
            var start = machine.ClockSource.CurrentValue.Ticks;
            var overflows = new List<ulong>();
            void RecordOverflow(bool asserted)
            {
                if(!asserted) return;
                overflows.Add(machine.ClockSource.CurrentValue.Ticks - start);
                bus.WriteDoubleWord(marker, after);
            }
            overflowIRQ.AddStateChangedHook(RecordOverflow);
            try
            {
                cpu.IsHalted = false;
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(2u));
            }
            finally
            {
                cpu.IsHalted = true;
                overflowIRQ.RemoveStateChangedHook(RecordOverflow);
            }
            var early = cpu.GetRegister(3).RawValue;
            var late = cpu.GetRegister(4).RawValue;
            if(overflows.Count != 1 || overflows[0] != 900 || !overflowIRQ.IsSet || early != before || late != after)
            {
                throw new RecoverableException($"Expected IRQ158 at 900 ns between SRAM loads of 0x{before:x} and 0x{after:x}, " +
                    $"observed assertions [{string.Join(", ", overflows)}] ns, IRQ158={overflowIRQ.IsSet}, R3=0x{early:x}, R4=0x{late:x}");
            }
            Console.WriteLine("INTM first overflow at 900 ns reaches the guest between two SRAM loads");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuINTMGuestLoadMultiple(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new MonitorFixture(machine).CheckGuestLoadMultiple(machine);
            Console.WriteLine("INTM LDMIA reads MON0 SEL, THD, TMR and STS once each in order");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuINTMCoincidentGate(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var fixture = new MonitorFixture(machine);
            fixture.CheckCoincidentGate(machine, reopenImmediately: false);
            machine.Reset();
            fixture.CheckCoincidentGate(machine, reopenImmediately: true);
            Console.WriteLine("INTM preserves both fractional PLL counts across a gate at overflow");
            Environment.ExitCode = 0;
        }

        private sealed class MonitorFixture
        {
            public MonitorFixture(IMachine machine)
            {
                bus = machine.SystemBus;
                nvic = (YuntuNVIC)machine["sysbus.nvic"];
                overflowIRQ = ((YuntuINTM)machine["sysbus.intm"]).IRQ;
                for(var monitor = 0; monitor < sources.Length; monitor++)
                {
                    sources[monitor] = new GPIO();
                    sources[monitor].Connect(nvic, SourceFirst + monitor);
                }
            }

            public void CheckRegisters()
            {
                Write(ClockControl, 1);
                Write(ClockSource, 3); // SIRC at 12 MHz.
                Write(ClockDividers, 11); // SLOW_BUS divided by 12, one cycle per microsecond.
                Equal(0, Read(GlobalControl), "global monitor starts disabled");
                Equal(0, Read(InterruptAck), "GINTACK reset value");
                for(var monitor = 0; monitor < sources.Length; monitor++)
                {
                    Equal(0, Read(Offset(monitor, Selection)), "monitor select reset value");
                    Equal(0xffffff, Read(Offset(monitor, Threshold)), "24-bit threshold reset value");
                    ExpectMonitor(monitor, 0, false);
                }
                Write(Offset(0, Selection), uint.MaxValue);
                Equal(EnableChannel | 0x3ff, Read(Offset(0, Selection)), "selection masks reserved bits");
                Write(Offset(0, Threshold), 0x7f000003);
                Equal(3, Read(Offset(0, Threshold)), "threshold masks reserved bits");
            }

            public void CheckLatency()
            {
                for(var monitor = 0; monitor < sources.Length; monitor++)
                {
                    SelectSource(monitor, (uint)(3 + 2 * monitor));
                }
                sources[0].Set(true);
                RunFor(5000);
                ExpectMonitor(0, 0, false);
                sources[0].Set(false);
                Write(GlobalControl, uint.MaxValue);
                Equal(1, Read(GlobalControl), "GEN masks reserved bits");
                foreach(var source in sources)
                {
                    source.Set(true);
                }
                Expect(Pending(SourceFirst), "the monitored IRQ is pending in NVIC");
                Expect(!nvic.IRQ.IsSet, "masked source IRQ cannot reach the CPU");
                RunFor(3000);
                for(var monitor = 0; monitor < sources.Length; monitor++)
                {
                    ExpectMonitor(monitor, 3, false);
                }
                RunFor(999);
                ExpectMonitor(0, 3, false);
                RunFor(1);
                ExpectMonitor(0, 4, true);
                ExpectMonitor(1, 4, false);
                Expect(overflowIRQ.IsSet, "threshold overflow asserts the INTM output");
                Expect(Pending(InterruptMonitorIRQ), "threshold overflow pends the INTM output IRQ");

                Acknowledge(SourceFirst - 1);
                RunFor(1000);
                ExpectMonitor(1, 5, false);
                Acknowledge(SourceFirst + 1);
                RunFor(1000);
                ExpectMonitor(1, 5, false);
                ExpectMonitor(2, 6, false);
                ExpectMonitor(3, 6, false);
                Equal(0, Read(InterruptAck), "the MCAL acknowledgement restores GINTACK to zero");
                RunFor(2000);
                ExpectMonitor(2, 8, true);
                ExpectMonitor(3, 8, false);
                RunFor(2000);
                ExpectMonitor(0, 10, true);
                ExpectMonitor(3, 10, true);

                sources[1].Set(false);
                sources[1].Set(true);
                ExpectMonitor(1, 0, false);
                RunFor(1000);
                ExpectMonitor(1, 1, false);
                Acknowledge(SourceFirst + 1);

                Equal(1, Read(Offset(0, Status)), "reading STS preserves OF0");
                Write(Offset(0, Counter), 0x98765432);
                ExpectMonitor(0, 0, false);
                Equal(1, Read(Offset(2, Status)), "resetting TMR0 preserves OF2");
                Equal(1, Read(Offset(3, Status)), "resetting TMR0 preserves OF3");
                Write(Offset(2, Counter), 0);
                ExpectMonitor(2, 0, false);
                Equal(1, Read(Offset(3, Status)), "resetting TMR2 leaves OF3 pending");
                Write(Offset(3, Counter), 0);
                ExpectMonitor(3, 0, false);
                Expect(!overflowIRQ.IsSet, "clearing the last overflow lowers the INTM output");
            }

            public void CheckClockGate()
            {
                Write(GlobalControl, 0);
                for(var monitor = 0; monitor < sources.Length; monitor++)
                {
                    sources[monitor].Set(false);
                    Write(Offset(monitor, Selection), 0);
                    Write(Offset(monitor, Counter), 0);
                }
                SelectSource(0, 4);
                Write(GlobalControl, 1);
                sources[0].Set(true);
                RunFor(4250);
                ExpectMonitor(0, 4, false);
                Write(ClockControl, 0);
                RunFor(20_000);
                Write(ClockControl, 1);
                ExpectMonitor(0, 4, false);
                RunFor(749);
                ExpectMonitor(0, 4, false);
                RunFor(1);
                ExpectMonitor(0, 5, true);
            }

            public void CheckPeripheralReset()
            {
                Write(ClockControl, 3); // Keep CLKEN set while pulsing SWREN.
                Expect(!overflowIRQ.IsSet, "SWREN lowers the INTM output");
                SelectSource(0, 0);
                Write(GlobalControl, 1);
                Write(InterruptAck, SourceFirst);
                sources[0].Set(false);
                sources[0].Set(true);
                RunFor(5000);
                Equal(0, Read(GlobalControl), "SWREN holds the global enable at reset");
                Equal(0, Read(InterruptAck), "SWREN holds the acknowledge register at reset");
                Equal(0, Read(Offset(0, Selection)), "SWREN rejects channel configuration");
                Equal(0xffffff, Read(Offset(0, Threshold)), "SWREN holds the threshold at reset");
                ExpectMonitor(0, 0, false);

                Write(ClockControl, 1);
                Equal(0, Read(GlobalControl), "SWREN clears global monitor enable");
                for(var monitor = 0; monitor < sources.Length; monitor++)
                {
                    Equal(0, Read(Offset(monitor, Selection)), "SWREN clears the monitor selection");
                    Equal(0xffffff, Read(Offset(monitor, Threshold)), "SWREN restores the threshold");
                    ExpectMonitor(monitor, 0, false);
                }
                SelectSource(0, 1);
                Write(GlobalControl, 1);
                RunFor(5000);
                ExpectMonitor(0, 0, false);
                sources[0].Set(false);
                sources[0].Set(true);
                RunFor(2000);
                ExpectMonitor(0, 2, true);
            }

            public void CheckAcknowledgementPulse()
            {
                var irqZero = new GPIO();
                irqZero.Connect(nvic, 0);
                SelectSource(1, 10);
                Write(Offset(2, Selection), EnableChannel);
                Write(Offset(2, Threshold), 10);
                sources[1].Set(true);
                irqZero.Set(true);
                RunFor(1000);
                Write(InterruptAck, SourceFirst + 1);
                sources[1].Set(false);
                sources[1].Set(true);
                RunFor(1000);
                ExpectMonitor(1, 1, false);
                ExpectMonitor(2, 2, false);
                Write(InterruptAck, 0);
                sources[1].Set(false);
                sources[1].Set(true);
                RunFor(2000);
                ExpectMonitor(1, 2, false);
                ExpectMonitor(2, 4, false);
                Write(InterruptAck, 0);
                RunFor(1000);
                ExpectMonitor(2, 4, false);
            }

            public void CheckSlowBusCycles()
            {
                Write(ClockControl, 3);
                Write(ClockControl, 1);
                Write(ClockDividers, 6); // SLOW_BUS divides 12 MHz by seven.
                SelectSource(0, 11);
                Write(GlobalControl, 1);
                sources[0].Set(false);
                sources[0].Set(true);
                RunFor(2375);
                ExpectMonitor(0, 4, false);
                Write(ClockControl, 0);
                RunFor(20_000);
                ExpectMonitor(0, 4, false);
                Write(ClockControl, 1);
                RunFor(4624);
                ExpectMonitor(0, 11, false);
                RunFor(1);
                ExpectMonitor(0, 12, true);
                Expect(overflowIRQ.IsSet, "the 84th source cycle asserts the threshold IRQ after the gate reopens");

                Write(Offset(0, Counter), 0);
                RunFor(2000);
                ExpectMonitor(0, 3, false);
                Write(ClockDividers, 4); // Switch to divide-by-five after three complete slow-bus cycles.
                ExpectMonitor(0, 3, false);
                RunFor(3749);
                ExpectMonitor(0, 11, false);
                RunFor(1);
                ExpectMonitor(0, 12, true);
            }

            public void CheckCoincidentRearm(IMachine machine)
            {
                const uint threshold = 3;
                const ulong intervalNanoseconds = 4000;
                StartCoincidentMonitors(machine, threshold);

                var rearmed = -1;
                overflowIRQ.AddStateChangedHook(RearmPeer);
                try
                {
                    RunFor(intervalNanoseconds - 1);
                    ExpectMonitor(0, threshold, false);
                    ExpectMonitor(1, threshold, false);
                    RunFor(1);
                    Expect(rearmed >= 0, "the first overflow rearms the other monitor at their shared deadline");
                    Equal(0, Read(Offset(rearmed, Counter)), "the queued expiration cannot add cycles after the TMR reset");
                    Equal(0, Read(Offset(rearmed, Status)), "the queued expiration cannot set OF after the TMR reset");
                    ExpectMonitor(1 - rearmed, threshold + 1, true);

                    RunFor(intervalNanoseconds - 1);
                    ExpectMonitor(rearmed, threshold, false);
                    RunFor(1);
                    ExpectMonitor(rearmed, threshold + 1, true);
                }
                finally
                {
                    overflowIRQ.RemoveStateChangedHook(RearmPeer);
                    sources[0].Set(false);
                    sources[1].Set(false);
                }

                void RearmPeer(bool asserted)
                {
                    if(!asserted || rearmed >= 0)
                    {
                        return;
                    }
                    rearmed = Read(Offset(0, Status)) == 0 ? 0 : 1;
                    Write(Offset(rearmed, Counter), 0);
                }
            }

            public void CheckCoincidentGate(IMachine machine, bool reopenImmediately)
            {
                const ulong clockStatus = ClockSource + 8, pllControl = ClockSource + 0x20;
                const uint fractionalPll = 0x00180a11, pllSource = 1, pllLocked = 1u << 5;
                ((YuntuCortexM)machine["sysbus.cpu"]).IsHalted = true;
                Write(ClockDividers, 6); // SLOW_BUS_CLK = (1,200,000,000 / 11) / 7 Hz.
                Write(pllControl, fractionalPll);
                Write(ClockSource, pllSource);
                RunFor(600_000);
                Equal(pllLocked | pllSource, Read(clockStatus) & (pllLocked | 3), "the fractional PLL is locked and selected");
                Write(ClockControl, 1);
                SelectSource(0, 0);
                SelectSource(1, 0);
                Write(GlobalControl, 1);

                var start = machine.ClockSource.CurrentValue.Ticks;
                ulong? gatedAt = null;
                void CloseGate(bool asserted)
                {
                    if(asserted && !gatedAt.HasValue)
                    {
                        gatedAt = machine.ClockSource.CurrentValue.Ticks - start;
                        Write(ClockControl, 0);
                        if(reopenImmediately)
                        {
                            Write(ClockControl, 1);
                        }
                    }
                }
                overflowIRQ.AddStateChangedHook(CloseGate);
                try
                {
                    sources[0].Set(true);
                    sources[1].Set(true);
                    RunFor(64);
                    ExpectMonitor(0, 0, false);
                    ExpectMonitor(1, 0, false);
                    // At 65 ns both expiries are queued with 78 carrier cycles elapsed and 77 due.
                    RunFor(1);
                    Expect(gatedAt == 65 && Pending(InterruptMonitorIRQ),
                        "the first IRQ158 assertion closes IPC113 at 65 ns");
                    if(!reopenImmediately)
                    {
                        Equal(0, Read(ClockControl), "IPC113 is closed");
                        RunFor(1_000);
                        ExpectMonitor(0, 1, true);
                        ExpectMonitor(1, 1, true);
                        Write(ClockControl, 1);
                    }
                    Equal(1, Read(ClockControl), "IPC113 is open");
                    RunFor(319);
                    ExpectMonitor(0, 5, true);
                    ExpectMonitor(1, 5, true);
                    RunFor(1);
                    ExpectMonitor(0, 6, true);
                    ExpectMonitor(1, 6, true);
                }
                finally
                {
                    overflowIRQ.RemoveStateChangedHook(CloseGate);
                    sources[0].Set(false);
                    sources[1].Set(false);
                }
            }

            public void CheckCoincidentThresholdChange(IMachine machine, bool changeClockDivider)
            {
                const uint oldThreshold = 3, newThreshold = 7;
                const ulong oldDeadlineNanoseconds = 4000;
                var newDeadlineNanoseconds = changeClockDivider ? 6000UL : 8000UL;
                StartCoincidentMonitors(machine, oldThreshold);

                var updated = -1;
                overflowIRQ.AddStateChangedHook(UpdatePeer);
                try
                {
                    RunFor(oldDeadlineNanoseconds - 1);
                    ExpectMonitor(0, oldThreshold, false);
                    ExpectMonitor(1, oldThreshold, false);
                    RunFor(1);
                    Expect(updated >= 0, "the first overflow updates the other threshold at their shared deadline");
                    Equal(newThreshold, Read(Offset(updated, Threshold)), "the peer stores its new threshold");
                    Equal(oldThreshold + 1, Read(Offset(updated, Counter)), "the threshold write preserves the four elapsed cycles");
                    ExpectMonitor(1 - updated, oldThreshold + 1, true);

                    RunFor(newDeadlineNanoseconds - oldDeadlineNanoseconds - 1);
                    ExpectMonitor(updated, newThreshold, false);
                    RunFor(1);
                    ExpectMonitor(updated, newThreshold + 1, true);
                }
                finally
                {
                    overflowIRQ.RemoveStateChangedHook(UpdatePeer);
                    sources[0].Set(false);
                    sources[1].Set(false);
                }

                void UpdatePeer(bool asserted)
                {
                    if(!asserted || updated >= 0)
                    {
                        return;
                    }
                    updated = Read(Offset(0, Status)) == 0 ? 0 : 1;
                    Equal(oldThreshold + 1, Read(Offset(updated, Counter)), "the peer counts the fourth cycle before the threshold write");
                    if(changeClockDivider)
                    {
                        Write(ClockDividers, 5); // Divide 12 MHz by six.
                        Equal(oldThreshold + 1, Read(Offset(updated, Counter)), "the divider change preserves the four elapsed cycles");
                    }
                    Write(Offset(updated, Threshold), newThreshold);
                }
            }

            public void CheckGuestAcknowledgement(IMachine machine, uint threshold)
            {
                machine.Reset();
                var cpu = (CortexM)machine["sysbus.cpu"];
                const uint vectors = 0x20000000, code = 0x20000400, handler = 0x20000500, observations = 0x20000800;
                Write(ClockControl, 1);
                Write(ClockSource, 3);
                Write(ClockDividers, 11); // 1 MHz INTM clock.
                SelectSource(0, threshold);
                Write(GlobalControl, 1);
                sources[0].Set(false);
                Write(0xe000e104, 1u << (SourceFirst - 32)); // Unmask source 40 in the NVIC.
                Write(vectors, 0x20001000);
                Write(vectors + 4, code | 1);
                Write(vectors + (16 + SourceFirst) * 4, handler | 1);
                Write(observations, uint.MaxValue);
                Write(observations + 4, uint.MaxValue);

                cpu.PerformanceInMips = 1;
                cpu.AssembleBlock(code, "wfi\nb .");
                cpu.AssembleBlock(handler, $@"
ldr r0, ={Base}
ldr r2, ={observations}
movs r1, #{SourceFirst}
.rept 80
nop
.endr
ldr r3, [r0, #0x18]
str r3, [r2]
.rept 150
nop
.endr
str r1, [r0, #4]
ldr r3, [r0, #0x18]
str r3, [r2, #4]
b .
");
                cpu.VectorTableOffset = vectors;

                ulong? requestTime = null, handlerEntry = null, overflowTime = null;
                machine.ScheduleAction(TimeInterval.FromMicroseconds(50u), _ =>
                {
                    requestTime = machine.ClockSource.CurrentValue.Ticks;
                    sources[0].Set(true);
                });
                void RecordHandlerEntry(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    handlerEntry = machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordOverflow(bool asserted)
                {
                    if(asserted)
                    {
                        overflowTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                }
                cpu.AddHook(handler, RecordHandlerEntry);
                overflowIRQ.AddStateChangedHook(RecordOverflow);
                cpu.IsHalted = false;
                try
                {
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(handler, RecordHandlerEntry);
                    overflowIRQ.RemoveStateChangedHook(RecordOverflow);
                    sources[0].Set(false);
                }
                Expect(requestTime.HasValue && handlerEntry.HasValue, "the external request reaches the guest handler");
                var entryCycles = (handlerEntry.Value - requestTime.Value) / TimeInterval.FromMicroseconds(1u).Ticks;
                var duringHandler = Read(observations);
                var afterAck = Read(observations + 4);
                Expect(duringHandler >= entryCycles + 83 && duringHandler <= entryCycles + 84,
                    $"TMR samples the running latency in the handler, got {duringHandler} cycles after request with entry at {entryCycles}");
                Expect(afterAck >= entryCycles + 235 && afterAck <= entryCycles + 236,
                    $"GINTACK stops at the guest store, got {afterAck} cycles after request with entry at {entryCycles}");
                var expiredBeforeAck = afterAck > threshold;
                ExpectMonitor(0, afterAck, expiredBeforeAck);
                Expect(overflowIRQ.IsSet == expiredBeforeAck, "the acknowledgement preserves the overflow state");
                var overflowDelay = overflowTime - requestTime;
                ulong? expectedDelay = expiredBeforeAck ? TimeInterval.FromMicroseconds(threshold + 1).Ticks : null;
                Expect(overflowDelay == expectedDelay, $"IRQ time after request should be {expectedDelay}, got {overflowDelay}");
            }

            public void CheckGuestLoadMultiple(IMachine machine)
            {
                const uint vectors = 0x20000000, entry = vectors + 0x100, threshold = 2;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var intm = (YuntuINTM)machine["sysbus.intm"];
                cpu.IsHalted = true;
                Write(ClockControl, 1);
                Write(ClockSource, 3);
                Write(ClockDividers, 11); // 1 MHz INTM clock.
                SelectSource(0, threshold);
                Write(GlobalControl, 1);
                Write(vectors, 0x20001000);
                Write(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                // MON0 overflows at 3 us and continues counting through the load at 4.5 us.
                cpu.AssembleBlock(entry, $@"
movw r0, #{(Base + FirstChannel) & 0xffff}
movt r0, #{(Base + FirstChannel) >> 16}
.rept 43
nop
.endr
ldmia.w r0!, {{r1-r4}}
wfi
b .");
                var reads = new List<(long Offset, uint Value)>();
                uint RecordRead(uint value, long offset)
                {
                    reads.Add((offset, value));
                    return value;
                }
                bus.SetHookAfterPeripheralRead<uint>(intm, RecordRead);
                try
                {
                    sources[0].Set(true);
                    cpu.IsHalted = false;
                    RunFor(6_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    sources[0].Set(false);
                    bus.SetHookAfterPeripheralRead<uint>(intm, null);
                }
                var expected = new uint[] { EnableChannel | SourceFirst, threshold, 4, 1 };
                Expect(reads.Count == expected.Length, $"expected four MON0 reads, observed {string.Join(", ", reads)}");
                for(var i = 0; i < expected.Length; i++)
                {
                    var offset = (long)FirstChannel + i * sizeof(uint);
                    Expect(reads[i] == (offset, expected[i]), $"expected MON0 +0x{offset:x} = 0x{expected[i]:x}, observed {reads[i]}");
                    Equal(expected[i], (uint)cpu.GetRegister(i + 1).RawValue, $"LDMIA loads R{i + 1}");
                }
                Equal((uint)Offset(1, Selection), (uint)cpu.GetRegister(0).RawValue, "LDMIA advances the base to MON1");
                ExpectMonitor(0, 6, true);
            }

            public void CheckGuestThresholdRearm(IMachine machine)
            {
                machine.Reset();
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var intm = (YuntuINTM)machine["sysbus.intm"];
                const uint vectors = 0x20000000, entry = 0x20000100, observations = 0x20000300;
                const uint threshold = 30, counterWrite = 0x5a;
                var thresholdAddress = Offset(0, Threshold);
                var writes = new List<(long Offset, uint Value)>();

                Write(ClockControl, 1);
                Write(ClockSource, 3);
                Write(ClockDividers, 11); // 1 MHz INTM clock.
                SelectSource(0, 1000);
                Write(GlobalControl, 1);
                sources[0].Set(false);
                sources[0].Set(true);
                Write(vectors, 0x20001000);
                Write(vectors + 4, entry | 1);
                Write(observations, 0);
                cpu.AssembleBlock(entry, $@"
ldr r0, ={thresholdAddress}
ldr r3, ={observations}
movs r1, #{threshold}
movs r2, #{counterWrite}
.rept 12
nop
.endr
stmia.w r0!, {{r1-r2}}
str r0, [r3]
wfi
b .");
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 1;
                bus.SetHookBeforePeripheralWrite<uint>(intm, RecordWrite);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(40_000);
                    Expect(writes.Count == 2, $"THD and TMR each dispatch once, got {string.Join(", ", writes)}");
                    Expect(writes[0] == ((long)(FirstChannel + Threshold), threshold)
                        && writes[1] == ((long)(FirstChannel + Counter), counterWrite), "the threshold write precedes the counter reset");
                    Equal((uint)thresholdAddress + 8, Read(observations), "the guest completes the address writeback");
                    Equal(threshold, Read(thresholdAddress), "the monitor keeps the newly programmed threshold");
                    Expect(!overflowIRQ.IsSet, "the pre-store instructions do not count toward the new interval");
                    RunFor(20_000);
                    Expect(overflowIRQ.IsSet, "the restarted measurement exceeds the new threshold");
                    Equal(1, Read(Offset(0, Status)), "the restarted monitor latches its overflow");
                }
                finally
                {
                    cpu.IsHalted = true;
                    bus.SetHookBeforePeripheralWrite<uint>(intm, null);
                    sources[0].Set(false);
                }

                uint RecordWrite(uint value, long offset)
                {
                    writes.Add((offset, value));
                    return value;
                }
            }

            public void CheckGuestGateFault(IMachine machine)
            {
                machine.Reset();
                const uint vectors = 0x20000000, entry = 0x20000100, handler = 0x20000200, observations = 0x20000300;
                const uint faultStatus = 0xe000ed28, unread = 0xa5, initial = 16, replacement = 32;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var threshold = Offset(0, Threshold);
                Write(ClockControl, 1);
                Write(threshold, initial);
                Write(ClockControl, 0);
                Equal(0, Read(ClockControl), "IPC113 starts closed");
                Write(vectors, 0x20001000);
                Write(vectors + 4, entry | 1);
                Write(vectors + 12, handler | 1);
                Write(observations, 0);
                cpu.AssembleBlock(entry, $@"
ldr r0, ={threshold}
ldr r2, ={observations}
movs r1, #{unread}
ldr.n r1, [r0]
str r1, [r2, #4]
movs r1, #{replacement}
str.n r1, [r0]
ldr r3, ={ClockControl}
movs r1, #1
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #8]
movs r1, #{replacement}
str r1, [r0]
ldr r1, [r0]
str r1, [r2, #12]
wfi
b .");
                cpu.AssembleBlock(handler, $@"
ldr r0, ={observations}
ldr r1, [r0]
adds r1, #1
str r1, [r0]
lsls r1, r1, #4
adds r0, r0, r1
mrs r1, ipsr
str r1, [r0]
ldr r2, ={faultStatus}
ldr r1, [r2, #16]
str r1, [r0, #8]
ldr r1, [r2]
str r1, [r0, #4]
str r1, [r2]
ldr r1, [sp, #24]
adds r1, #2
str r1, [sp, #24]
bx lr");
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.IsHalted = false;
                try
                {
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                Equal(2, Read(observations), "a load and store to INTM.MON0.THD with IPC113 closed both fault");
                CheckFault(observations + 16, "load");
                CheckFault(observations + 32, "store");
                Equal(unread, Read(observations + 4), "the faulting load leaves its destination register unchanged");
                Equal(initial, Read(observations + 8), "the faulting store leaves INTM.MON0.THD unchanged");
                Equal(1, Read(ClockControl), "only the INTM bus clock is enabled");
                Equal(replacement, Read(observations + 12), "the guest can write and read INTM.MON0.THD with the bus clock");
                ExpectMonitor(0, 0, false);
                Expect(!overflowIRQ.IsSet, "threshold access leaves the disabled monitor IRQ low");

                void CheckFault(ulong record, string operation)
                {
                    Equal(3, Read(record), $"the INTM threshold {operation} raises HardFault");
                    Equal(0x8200, Read(record + 4) & 0xff00, $"the INTM threshold {operation} causes a precise BusFault");
                    Equal((uint)threshold, Read(record + 8), $"BFAR identifies INTM.MON0.THD for the {operation}");
                }
            }

            private void StartCoincidentMonitors(IMachine machine, uint threshold)
            {
                machine.Reset();
                ((YuntuCortexM)machine["sysbus.cpu"]).IsHalted = true;
                Write(ClockControl, 1);
                Write(ClockSource, 3);
                Write(ClockDividers, 11); // 1 MHz INTM clock.
                SelectSource(0, threshold);
                SelectSource(1, threshold);
                Write(GlobalControl, 1);
                sources[0].Set(false);
                sources[1].Set(false);
                sources[0].Set(true);
                sources[1].Set(true);
            }

            private void SelectSource(int monitor, uint threshold)
            {
                Write(Offset(monitor, Selection), EnableChannel | (uint)(SourceFirst + monitor));
                Write(Offset(monitor, Threshold), threshold);
            }

            private void Acknowledge(int source)
            {
                Write(InterruptAck, (uint)source);
                Write(InterruptAck, 0);
            }

            private bool Pending(int source)
                => (Read(InterruptPending + (uint)(source / 32 * 4)) & (1u << (source % 32))) != 0;

            private void ExpectMonitor(int monitor, uint count, bool overflow)
            {
                Equal(count, Read(Offset(monitor, Counter)), $"monitor {monitor} counter");
                Equal(overflow ? 1u : 0u, Read(Offset(monitor, Status)), $"monitor {monitor} overflow");
            }

            private static ulong Offset(int monitor, ulong register)
                => Base + FirstChannel + ChannelStride * (uint)monitor + register;

            private uint Read(ulong address) => bus.ReadDoubleWord(address);
            private void Write(ulong address, uint value) => bus.WriteDoubleWord(address, value);
            private static void RunFor(ulong nanoseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

            private static void Equal(uint expected, uint actual, string description)
                => Expect(actual == expected, $"{description}: expected 0x{expected:x}, got 0x{actual:x}");

            private static void Expect(bool condition, string description)
            {
                if(!condition)
                {
                    throw new RecoverableException(description);
                }
            }

            private const ulong Base = 0x40071000, GlobalControl = Base, InterruptAck = Base + 4;
            private const ulong FirstChannel = 0x10, ChannelStride = 0x10, Selection = 0, Threshold = 4, Counter = 8, Status = 12;
            private const ulong ClockSource = 0x4007c000, ClockDividers = 0x4007c004, ClockControl = 0x4007d1c4;
            private const ulong InterruptPending = 0xe000e200;
            private const int SourceFirst = 40, InterruptMonitorIRQ = 158;
            private const uint EnableChannel = 1u << 31;
            private readonly GPIO[] sources = new GPIO[4];
            private readonly IBusController bus;
            private readonly YuntuNVIC nvic;
            private readonly GPIO overflowIRQ;
        }
    }
}
