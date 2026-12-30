using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Peripherals.UART;
using Antmicro.Renode.Time;
using static Antmicro.Renode.YuntuUCOMPeer;

namespace Antmicro.Renode
{
    public static class YuntuCANLightingTests
    {
        private const uint LightingId = 0x1f0, BrightnessId = 0x2a4, ReportId = 0x26d;

        public static void CheckYuntuCANLightingReplay(this IMachine machine, bool receiveOverPin)
        {
            Environment.ExitCode = 1;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var uart = (YuntuLINFlexD)machine["sysbus.socUart"];
            var gpioC = (YuntuGPIO)machine["sysbus.gpioc"];
            var transmitEdges = new List<(ulong Time, bool High)>();
            var transmittedBytes = new List<(ulong End, byte Value)>();
            if(receiveOverPin)
            {
                gpioC.OnGPIO(14, true);
                transmitEdges.Add((machine.ClockSource.CurrentValue.Ticks, gpioC.IsDrivingHigh(15)));
                gpioC.OutputsChanged += CaptureTransmitEdge;
                uart.CharReceived += CaptureTransmittedByte;
            }
            var peer = new YuntuUCOMPeer(receiveOverPin ? value => DriveByte(machine, gpioC, value) : uart.WriteChar);
            using var decoder = receiveOverPin ? new YuntuUCOMWire(machine, peer.Receive) : null;
            if(!receiveOverPin) uart.CharReceived += peer.Receive;
            try
            {
                if(receiveOverPin)
                {
                    peer.Connect(decoder);
                }
                else
                {
                    CheckCAN0BootTransmission(machine, can, peer);
                }
                Expect(peer.TurnIndicators == 0, "initial UCOM telltales are off");
                using var pins = receiveOverPin ? new YuntuCANPeer(machine, ReportId) : null;

                // Selected 1F0 frames and interframe times from raw/captures/51_app_lock_unlock.log.
                Replay("00000000FFFF0528", 51_043);
                Expect(peer.TurnIndicators == 0, "captured baseline keeps the telltales off");
                Replay("09000000FFFF06C0", 48_806);
                Expect(peer.TurnIndicators == 3, "captured hazard frame lights both UCOM telltales");
                Replay("09000000FFFF07EF", 51_826);
                Replay("09000000FFFF0875", 48_543);
                Replay("09000000FFFF095A", 230_000);
                Expect(peer.TurnIndicators == 3, "telltales remain on just before the receive timeout");
                peer.RunFor(60_000);
                Expect(peer.TurnIndicators == 0, "the original firmware publishes both telltales off after CAN silence");
                if(receiveOverPin)
                {
                    // Synthetic one-hot inputs distinguish both arrows and both beam indicators.
                    CheckLights("0100000000000000", 1);
                    CheckLights("0800000000000000", 2);
                    CheckLights("0004000000000000", 4);
                    CheckLights("0080000000000000", 8);
                    CheckLights("0984000000000000", 15);
                    peer.RunFor(180_000);
                    Expect(peer.LightingIndicators == 15, "all four indicators remain on after 230 ms");
                    peer.RunFor(60_000);
                    Expect(peer.LightingIndicators == 0, "all four indicators expire after CAN silence");
                    pins.Finish();
                    CheckTransmitPin(transmitEdges, transmittedBytes);
                }
                else
                {
                    CheckCAN1LegacyFifo(machine, peer);
                }

                void Replay(string data, ulong microseconds)
                {
                    if(receiveOverPin) pins.Send(LightingId, Convert.FromHexString(data));
                    else can.QueueReplayFrame($"{LightingId:X3}#{data}");
                    peer.RunFor(microseconds);
                    pins?.CheckPending();
                }

                void CheckLights(string data, byte expected)
                {
                    var before = peer.LightingReports;
                    Replay(data, 50_000);
                    Expect(peer.LightingReports > before && peer.LightingIndicators == expected,
                        $"1F0#{data} must produce a fresh 4200 low nibble {expected:x}, got {peer.LightingIndicators:x}");
                }
            }
            finally
            {
                if(!receiveOverPin) uart.CharReceived -= peer.Receive;
                uart.CharReceived -= CaptureTransmittedByte;
                gpioC.OutputsChanged -= CaptureTransmitEdge;
            }
            Console.WriteLine("Original firmware published CAN hazard indicators and their timeout over UCOM");
            Environment.ExitCode = 0;

            void CaptureTransmitEdge(uint outputs)
            {
                var high = (outputs & (1u << 15)) != 0;
                if(high != transmitEdges[transmitEdges.Count - 1].High)
                {
                    transmitEdges.Add((machine.ClockSource.CurrentValue.Ticks, high));
                }
            }

            void CaptureTransmittedByte(byte value)
                => transmittedBytes.Add((machine.ClockSource.CurrentValue.Ticks, value));
        }

        private static void CheckCAN0BootTransmission(IMachine machine, YuntuFlexCAN can, YuntuUCOMPeer peer)
        {
            var bus = machine.SystemBus;
            var cpu = machine["sysbus.cpu"];
            const long mailboxControl = 0x80 + 24 * 16;
            const uint frameId = 0x26d, idMask = 0x1fffffffu, codeMask = 0xfu << 24, transmit = 0xcu << 24;
            const uint dlcMask = 0xfu << 16, eightBytes = 8u << 16;
            uint control = 0, firstWord = 0, lastWord = 0;
            var activations = 0;
            CANMessageFrame firstFrame = null;

            uint ObserveActivation(uint value, long offset)
            {
                if(firstFrame == null && offset == mailboxControl && (value & codeMask) == transmit
                    && bus.TryGetTransactionInitiator(out var initiator) && ReferenceEquals(initiator, cpu)
                    && (can.ReadDoubleWord(mailboxControl + 4) & idMask) == frameId << 18)
                {
                    if(++activations == 1)
                    {
                        control = value;
                        firstWord = can.ReadDoubleWord(mailboxControl + 8);
                        lastWord = can.ReadDoubleWord(mailboxControl + 12);
                    }
                }
                return value;
            }

            void ObserveFrame(CANMessageFrame frame)
            {
                if(frame.Id == frameId)
                {
                    firstFrame ??= frame;
                }
            }

            bus.SetHookBeforePeripheralWrite<uint>(can, ObserveActivation);
            can.FrameSent += ObserveFrame;
            try
            {
                peer.Connect();
            }
            finally
            {
                can.FrameSent -= ObserveFrame;
                bus.SetHookBeforePeripheralWrite<uint>(can, null);
            }
            Expect(activations == 1, $"the first CAN0 0x26D frame follows one original CPU activation of MB24, observed {activations}");
            Expect((control & dlcMask) == eightBytes, "the original CPU activates MB24 with DLC 8");
            Expect(firstFrame is { ExtendedFormat: false, RemoteFrame: false, FDFormat: false },
                "MB24 transmits standard classical data frame 0x26D during boot");
            var expectedPayload = $"{firstWord:X8}{lastWord:X8}";
            var transmittedPayload = Convert.ToHexString(firstFrame.Data);
            Expect(transmittedPayload == expectedPayload, $"MB24 transmits the CPU's payload {expectedPayload}, observed {transmittedPayload}");
        }

        private static void CheckCAN1LegacyFifo(IMachine machine, YuntuUCOMPeer peer)
        {
            var can = (YuntuFlexCAN)machine["sysbus.can1"];
            var bus = machine.SystemBus;
            const long interruptFlags = 0x30, fifoIdentifier = 0x84, fifoLastDataWord = 0x8c;
            const uint fifoEnable = 1u << 29, dmaEnable = 1u << 15, framesAvailable = 1u << 5;
            const uint mediaStatusId = 0xf7;
            Expect((can.ReadDoubleWord(0) & (fifoEnable | dmaEnable)) == fifoEnable,
                "the original firmware configures CAN1 for CPU service of its legacy FIFO");
            Expect((can.ReadDoubleWord(interruptFlags) & framesAvailable) == 0, "the CAN1 FIFO is initially empty");

            var acknowledgements = 0;
            var received = (Id: 0u, LastData: 0u, Irq: false);
            uint ObserveAcknowledge(uint value, long offset)
            {
                if(offset == interruptFlags && (value & framesAvailable) != 0
                    && (can.ReadDoubleWord(interruptFlags) & framesAvailable) != 0)
                {
                    acknowledgements++;
                    received = (can.ReadDoubleWord(fifoIdentifier), can.ReadDoubleWord(fifoLastDataWord), can.Mailbox0To15.IsSet);
                }
                return value;
            }

            bus.SetHookBeforePeripheralWrite<uint>(can, ObserveAcknowledge);
            try
            {
                // The normal CAN1 media-status format used by control.py: playing at volume 5.
                can.QueueReplayFrame("0F7#0000000000150000");
                peer.RunFor(20_000);
            }
            finally
            {
                bus.SetHookBeforePeripheralWrite<uint>(can, null);
            }
            Expect(acknowledgements == 1, $"the original firmware acknowledges one CAN1 FIFO frame, observed {acknowledgements}");
            Expect(received == (mediaStatusId << 18, 0x00150000u, true),
                $"CAN1 makes the media-status frame available with its IRQ, observed ID=0x{received.Id:x8}, data=0x{received.LastData:x8}, IRQ={received.Irq}");
            Expect((can.ReadDoubleWord(interruptFlags) & framesAvailable) == 0, "the original firmware drains the CAN1 FIFO");
        }

        private static string DriveBacklight(IMachine machine, YuntuUCOMPeer peer, YuntuCANPeer can, int level, bool lampsOn,
            ushort basisPoints, byte brightness)
        {
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            var mux = (YuntuPinControl)machine["sysbus.pctrla"];
            var bus = machine.SystemBus;
            const ulong appliedDuty = 0x1ffffc0a; // Basis points in both original banks.
            const int channel = 6, pin = 12;
            var lamps = new byte[8];
            if(lampsOn) lamps[1] = 8;
            var request = new byte[8];
            request[4] = (byte)(level << 3);
            var frame = $"{BrightnessId:X3}#{Convert.ToHexString(request)}";
            var deadline = machine.ClockSource.CurrentValue;
            for(var step = 0; step < 40; step++)
            {
                // The UART request shifts while the two CAN frames arbitrate on the bus.
                deadline += TimeInterval.FromMilliseconds(40u);
                can.Send(LightingId, lamps);
                can.Send(BrightnessId, request);
                if(!peer.BacklightAcknowledged && step < 5) peer.SendBacklightRequest();
                peer.RunFor(deadline - machine.ClockSource.CurrentValue);
                can.CheckPending();
                // The compare register and LCD byte can round to their final values a step early.
                if(bus.ReadWord(appliedDuty) == basisPoints && timer.GetDuty(channel) == brightness) break;
            }
            Expect(peer.BacklightAcknowledged, "the original UCOM peer acknowledges B101");
            Expect(bus.ReadWord(appliedDuty) == basisPoints,
                $"the firmware finished the ramp to {basisPoints} basis points, observed {bus.ReadWord(appliedDuty)}");
            Expect(mux.IsSelected(pin, 2) && timer.GetPadOutput(channel).HasValue && timer.GetDuty(channel) == brightness,
                $"PA12 drives brightness {brightness} for {frame}, observed {timer.GetDuty(channel)}");
            return frame;
        }

        public static void CheckYuntuBacklightReplay(this IMachine machine, string backlight)
        {
            Environment.ExitCode = 1;
            var gpioC = (YuntuGPIO)machine["sysbus.gpioc"];
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            var port = (YuntuGPIO)machine["sysbus.gpioa"];
            var peer = new YuntuUCOMPeer(value => DriveByte(machine, gpioC, value));
            var bus = machine.SystemBus;
            const int channel = 6, pin = 12;
            const ulong period = 50_000; // 600 counts with the firmware's 12 MHz counter.
            ((YuntuBoardInputs)machine["sysbus.boardInputs"]).ConnectBacklight(backlight);
            gpioC.OnGPIO(14, true);
            using var decoder = new YuntuUCOMWire(machine, peer.Receive);
            peer.Connect(decoder);
            using var can = new YuntuCANPeer(machine, ReportId);
            Expect(timer.GetDuty(channel) == 0, "the original firmware waits for the display request");
            CheckLevel(1, true, 1250, 32, 524);
            CheckLevel(9, true, 6500, 166, 209);
            CheckLevel(9, false, 5500, 140, 269);
            can.Finish();
            Console.WriteLine("Original firmware drove CAN backlight levels 1 and 9 through PA12 to the LCD");
            Environment.ExitCode = 0;

            void CheckLevel(int level, bool lampsOn, ushort basisPoints, byte brightness, uint firstCompare)
            {
                can.Responses.Clear();
                var frame = DriveBacklight(machine, peer, can, level, lampsOn, basisPoints, brightness);
                Expect(can.Responses.All(response => response.Data.Length == 8), "0x26D carries eight data bytes");
                var echoes = can.Responses.Select(response => (Time: response.Time.Ticks, Level: response.Data[4] >> 3)).ToList();
                var expectedEcho = lampsOn ? level : 0;
                // Ignore a frame already queued before the new request.
                var start = echoes.FindIndex(sample => sample.Level == expectedEcho);
                Expect(start >= 0 && echoes.Count - start >= 4,
                    $"expected a 0x26D burst and periodic report for level {expectedEcho}, observed {string.Join(", ", echoes)}");
                for(var i = start + 1; i < echoes.Count; i++)
                {
                    var elapsed = echoes[i].Time - echoes[i - 1].Time;
                    var interval = i - start <= 2 ? 20_000_000UL : 100_000_000UL;
                    Expect(echoes[i].Level == expectedEcho && elapsed >= interval - 5_000_000 && elapsed <= interval + 5_000_000,
                        $"expected 0x26D level {expectedEcho} after {interval} ns, observed {echoes[i].Level} after {elapsed} ns");
                }
                var first = bus.ReadDoubleWord(0x4004a204);
                var last = bus.ReadDoubleWord(0x4004a208);
                Expect(bus.ReadDoubleWord(0x4004a034) == 599 &&
                    first == firstCompare && last == 599,
                    $"PA12 uses eTMR1 CH6 for {frame}, observed compare {first}..{last}, duty {timer.GetDuty(channel)}");

                var edges = new List<ulong>();
                var high = port.IsDrivingHigh(pin);
                void RecordEdge(uint outputs)
                {
                    var next = (outputs & (1u << pin)) != 0;
                    if(next == high) return;
                    high = next;
                    if(high || edges.Count != 0) edges.Add(machine.ClockSource.CurrentValue.Ticks);
                }
                port.OutputsChanged += RecordEdge;
                try
                {
                    peer.RunFor(150);
                }
                finally
                {
                    port.OutputsChanged -= RecordEdge;
                }
                Expect(edges.Count >= 3 && edges[2] - edges[0] == period,
                    $"PA12 repeats every {period} ns for {frame}, observed {string.Join(", ", edges)}");
                var width = edges[1] - edges[0];
                var expectedWidth = (last - first) * period;
                Expect(width >= expectedWidth / 600 && width <= (expectedWidth + 599) / 600,
                    $"PA12 high time follows both compare registers for {frame}, observed {width} ns");
                Expect((width * 255 + period / 2) / period == brightness &&
                    File.ReadAllBytes(backlight).SequenceEqual(new[] { brightness }),
                    $"the measured PA12 waveform and the LCD byte agree on brightness {brightness}");
            }
        }

        public static void CheckYuntuUCOMResetRequest(this IMachine machine, bool bankB)
        {
            Environment.ExitCode = 1;
            var (resetVector, scheduler, receivedPayloadStore, pmRequest, pmDispatch, aircrStore, pendingReset) = bankB
                ? (0x7220UL, 0x51220UL, 0x38de6UL, 0x1d4fcUL, 0x1cc60UL, 0x4fabcUL, 0x1fff4558UL)
                : (0x7970UL, 0x52484UL, 0x39b0aUL, 0x1ddd8UL, 0x1d53cUL, 0x50d20UL, 0x1fff4568UL);
            const ulong resetStatus = 0x4007f000;
            var (writeRecord, crcVerdict, staging) = bankB
                ? (0x1b88cu, 0x1b03cu, 0x1fff439cu)
                : (0x1c15cu, 0x1b90cu, 0x1fff43a8u);
            const uint journal = 0x00100000;
            const byte softwareDiagnostic = 0x20, ucomPowerReason = 3;
            const uint ucomRequest = 0x8c260009, noRequest = 0x1d0f0000, softwareReset = 1u << 8;
            const uint aircrKeyAndSoftwareReset = 0x05fa0004, aircrKeyAndResetMask = 0xffff0004;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var gpioC = (YuntuGPIO)machine["sysbus.gpioc"];
            var muxC = (YuntuPinControl)machine["sysbus.pctrlc"];
            var muxA = (YuntuPinControl)machine["sysbus.pctrla"];
            var timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            const int backlightPin = 12, backlightChannel = 6;
            var backlightReleased = false;
            var bus = machine.SystemBus;
            var peer = new YuntuUCOMPeer(value => DriveByte(machine, gpioC, value));
            var restartedPeer = new YuntuUCOMPeer(value => DriveByte(machine, gpioC, value));
            var resetVectorEntries = 0;
            var schedulerEntries = 0;
            var resetWrites = 0;
            uint secondResetStatus = 0;
            ulong? receivedPayload = null;
            var requestIssued = false;
            var requestedByPm = false;
            var dispatchedByPm = false;
            byte[] beforeWrite = null;
            byte[] verifiedRecord = null;

            // Start a fresh decoder at the reset vector so it captures early boot traffic.
            void ObserveUCOMByte(byte value) => (resetVectorEntries < 2 ? peer : restartedPeer).Receive(value);

            void ObserveResetVector(ICpuSupportingGdb _, ulong __)
            {
                if(++resetVectorEntries == 2)
                {
                    secondResetStatus = bus.ReadDoubleWord(resetStatus);
                }
            }

            void ObserveScheduler(ICpuSupportingGdb _, ulong __) => schedulerEntries++;

            void ObserveReset(IMachine _)
            {
                backlightReleased = muxA.IsSelected(backlightPin, 0) &&
                    timer.GetPadOutput(backlightChannel) == null && timer.GetDuty(backlightChannel) == 0;
            }

            void ObserveRecordWrite(ICpuSupportingGdb _, ulong __)
            {
                if(resetVectorEntries == 2 && cpu.GetRegister(0).RawValue == IPKDFlashJournal.ResetRecord && beforeWrite == null)
                {
                    beforeWrite = bus.ReadBytes(journal, IPKDFlashJournal.Size);
                }
            }

            void ObserveReadback(ICpuSupportingGdb _, ulong __)
            {
                // Boot also reads the previous record, which can already contain RSSR.SW's diagnostic byte.
                if(beforeWrite != null && verifiedRecord == null &&
                    cpu.GetRegister(0).RawValue == IPKDFlashJournal.ResetRecord && cpu.GetRegister(1).RawValue == 1)
                {
                    verifiedRecord = bus.ReadBytes(staging, IPKDFlashJournal.ResetRecordSize);
                }
            }

            void ObserveReceivedPayload(ICpuSupportingGdb _, ulong __)
            {
                if(requestIssued)
                {
                    receivedPayload = cpu.GetRegister(2).RawValue;
                }
            }

            void ObservePmRequest(ICpuSupportingGdb _, ulong __)
                => requestedByPm |= requestIssued && cpu.GetRegister(0).RawValue == ucomRequest;

            void ObservePmDispatch(ICpuSupportingGdb _, ulong __)
                => dispatchedByPm |= requestedByPm && bus.ReadDoubleWord(pendingReset) == ucomRequest;

            void ObserveAircrStore(ICpuSupportingGdb _, ulong __)
            {
                if(dispatchedByPm && (cpu.GetRegister(3).RawValue & aircrKeyAndResetMask) == aircrKeyAndSoftwareReset)
                {
                    resetWrites++;
                }
            }

            gpioC.OnGPIO(14, true);
            using var decoder = new YuntuUCOMWire(machine, ObserveUCOMByte);
            machine.MachineReset += ObserveReset;
            cpu.AddHook(resetVector, ObserveResetVector);
            cpu.AddHook(scheduler, ObserveScheduler);
            cpu.AddHook(receivedPayloadStore, ObserveReceivedPayload);
            cpu.AddHook(pmRequest, ObservePmRequest);
            cpu.AddHook(pmDispatch, ObservePmDispatch);
            cpu.AddHook(aircrStore, ObserveAircrStore);
            cpu.AddHook(writeRecord, ObserveRecordWrite);
            cpu.AddHook(crcVerdict, ObserveReadback);
            try
            {
                ConnectWhenReady(peer);
                peer.RunFor(100_000);
                SetBrightness(peer, 1, 1250, 32);
                var pending = bus.ReadDoubleWord(pendingReset);
                Expect(resetVectorEntries == 1 && schedulerEntries == 1 && pending == noRequest,
                    $"the UCOM request starts in the first boot with the PM arbiter idle, observed pending=0x{pending:x8}");
                requestIssued = true;
                for(var attempt = 0; attempt < 3 && receivedPayload != 1; attempt++)
                {
                    peer.SendResetRequest();
                    peer.RunFor(100_000);
                }
                for(var poll = 0; poll < 10 && !requestedByPm; poll++)
                {
                    peer.RunFor(100_000);
                }
                Expect(receivedPayload == 1 && requestedByPm,
                    $"the UCOM handler stores payload 1 and the PM task requests reset, observed payload=" +
                    $"{receivedPayload?.ToString("x2") ?? "none"}, queued={requestedByPm}, " +
                    $"pending=0x{bus.ReadDoubleWord(pendingReset):x8}");
                peer.RunFor(1_100_000);
                Expect(dispatchedByPm, $"the PM task dispatches reset reason 0x8C260009, " +
                    $"observed pending=0x{bus.ReadDoubleWord(pendingReset):x8}, AIRCR writes={resetWrites}, " +
                    $"vectors={resetVectorEntries}, scheduler={schedulerEntries}");
                Expect(resetWrites == 1 && resetVectorEntries == 2 && secondResetStatus == softwareReset,
                    $"the firmware writes SYSRESETREQ once and reenters its reset vector with RSSR.SW, " +
                    $"observed AIRCR writes={resetWrites}, entries={resetVectorEntries}, RSSR=0x{secondResetStatus:x8}");
                Expect(schedulerEntries == 2, "the original firmware returns to FreeRTOS after the UCOM reset");
                Expect(backlightReleased, "SYSRESETREQ releases PA12 and clears the eTMR1 channel 6 duty before startup");

                ConnectWhenReady(restartedPeer);
                SetBrightness(restartedPeer, 9, 6500, 166);
                for(var poll = 0; poll < 5 && verifiedRecord == null; poll++)
                {
                    restartedPeer.RunFor(100_000);
                }
                Expect(bus.ReadDoubleWord(resetStatus) == 0, "the original firmware clears RSSR.SW");
                Expect(beforeWrite != null && verifiedRecord != null,
                    "the second boot writes record 0x15 and accepts its CRC on readback");
                Expect(verifiedRecord[60] == softwareDiagnostic && verifiedRecord[61] == ucomPowerReason,
                    $"the reset diagnostic and UCOM power reason reach DFlash, observed {verifiedRecord[60]:x2} {verifiedRecord[61]:x2}");
                var afterWrite = bus.ReadBytes(journal, IPKDFlashJournal.Size);
                Expect(IPKDFlashJournal.ContainsNewResetRecord(beforeWrite, afterWrite, verifiedRecord),
                    "the firmware readback matches a new active DFlash record 0x15 with a valid CRC");
                Expect(resetWrites == 1 && resetVectorEntries == 2 && schedulerEntries == 2,
                    "the second UCOM session completes in the second firmware boot");
            }
            finally
            {
                machine.MachineReset -= ObserveReset;
                cpu.RemoveHook(resetVector, ObserveResetVector);
                cpu.RemoveHook(scheduler, ObserveScheduler);
                cpu.RemoveHook(receivedPayloadStore, ObserveReceivedPayload);
                cpu.RemoveHook(pmRequest, ObservePmRequest);
                cpu.RemoveHook(pmDispatch, ObservePmDispatch);
                cpu.RemoveHook(aircrStore, ObserveAircrStore);
                cpu.RemoveHook(writeRecord, ObserveRecordWrite);
                cpu.RemoveHook(crcVerdict, ObserveReadback);
            }
            Console.WriteLine($"Original bank {(bankB ? 'B' : 'A')} processed the UCOM reset request and returned to FreeRTOS");
            Environment.ExitCode = 0;

            void SetBrightness(YuntuUCOMPeer session, int level, ushort duty, byte brightness)
            {
                using var can = new YuntuCANPeer(machine, ReportId);
                DriveBacklight(machine, session, can, level, true, duty, brightness);
                can.Finish();
            }

            void ConnectWhenReady(YuntuUCOMPeer session)
            {
                bool PinsReady() => muxC.IsSelected(14, 5) && muxC.IsSelected(15, 5);
                for(var poll = 0; poll < 12 && !PinsReady(); poll++)
                {
                    session.RunFor(100_000);
                }
                Expect(PinsReady(), $"boot {resetVectorEntries} configures the PC14 and PC15 UCOM muxes");
                session.Handshake(decoder);
            }
        }

        private static (ulong ResetVector, ulong Scheduler) BootAddresses(bool bankB)
            => bankB ? (0x7220UL, 0x51220UL) : (0x7970UL, 0x52484UL);

        public static void CheckYuntuUCOMStreamReset(this IMachine machine, bool bankB)
        {
            Environment.ExitCode = 1;
            const uint softwareReset = 1u << 8;
            var (_, scheduler) = BootAddresses(bankB);
            var cpu = (CortexM)machine["sysbus.cpu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var schedulerEntries = 0;
            var resets = 0;
            void OnScheduler(ICpuSupportingGdb _, ulong __) => schedulerEntries++;
            void OnReset(IMachine _)
            {
                resets++;
                cpu.IsHalted = true;
            }

            cpu.AddHook(scheduler, OnScheduler);
            machine.MachineReset += OnReset;
            try
            {
                CheckBankSession(machine, bankB, afterReset: false, viaStream: true);
                Expect(schedulerEntries == 1 && resets == 0, "the incomplete echo reached the first boot");

                // Inject SYSRESETREQ at the RCU so SRAM survives the reset between the payload and CRC.
                rcu.OnGPIO(0, true);
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(1));
                Expect(resets == 1 && cpu.IsHalted && rcu.ReadDoubleWord(0) == softwareReset,
                    "a single software reset must interrupt the stream before the next reset handler");
                CheckReset(machine);
                cpu.IsHalted = false;
                CheckBankSession(machine, bankB, afterReset: true, viaStream: true);
                Expect(schedulerEntries == 2 && resets == 1, "the second boot recovered UCOM without another reset");
            }
            finally
            {
                machine.MachineReset -= OnReset;
                cpu.RemoveHook(scheduler, OnScheduler);
            }
            Console.WriteLine($"Original bank {(bankB ? 'B' : 'A')} discarded the interrupted UCOM stream frame after software reset");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuUCOMHeartbeatRecovery(this IMachine machine, bool bankB)
        {
            Environment.ExitCode = 1;
            var (resetVector, scheduler) = BootAddresses(bankB);
            var (_, stateSlot) = ReceiverAddresses(bankB);
            var cpu = (CortexM)machine["sysbus.cpu"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            var peer = new YuntuUCOMPeer(value => DriveByte(machine, gpio, value));
            var boots = 0;
            var schedulerEntries = 0;
            void OnReset(ICpuSupportingGdb _, ulong __) => boots++;
            void OnScheduler(ICpuSupportingGdb _, ulong __) => schedulerEntries++;
            uint Remaining() => machine.SystemBus.ReadDoubleWord(machine.SystemBus.ReadDoubleWord(stateSlot) + 0xc);

            gpio.OnGPIO(14, true);
            cpu.AddHook(resetVector, OnReset);
            cpu.AddHook(scheduler, OnScheduler);
            using var decoder = new YuntuUCOMWire(machine, peer.Receive);
            try
            {
                peer.Connect(decoder);
                Expect(peer.HeartbeatCounter == 0, "the first 0x7201 starts at zero");
                for(var i = 0; i < 4; i++)
                {
                    peer.SendHeartbeat();
                    peer.RunFor(1_000_000);
                }
                var acknowledgements = peer.HeartbeatAcknowledgements;
                peer.SendHeartbeat();
                peer.RunFor(100_000);
                Expect(acknowledgements > 0 && peer.HeartbeatAcknowledgements > acknowledgements,
                    "the original receiver acknowledged 0x809e in distinct batches");
                var pending = Remaining();
                Expect(pending is > 0 and < 32, "the last heartbeat leaves a partial 32-byte receive batch");

                // The last frame completes a batch containing the preceding heartbeats.
                peer.RunFor(2_890_000);
                Expect(Remaining() == pending && peer.HeartbeatCounter > 0,
                    "the partial batch survives 2990 ms without another SoC heartbeat");
                peer.RunFor(20_000);
                Expect(Remaining() == 32, "the UCOM receiver starts a fresh batch by 3010 ms");
                peer.Handshake(decoder);
                Expect(peer.HeartbeatCounter == 0, "the new UCOM session starts 0x7201 at zero");
                peer.RunFor(1_050_000);
                Expect(peer.HeartbeatCounter == 1, "the recovered session advances 0x7201");
                Expect(boots == 1 && schedulerEntries == 1, "UCOM recovers without restarting the CPU or FreeRTOS");
            }
            finally
            {
                cpu.RemoveHook(resetVector, OnReset);
                cpu.RemoveHook(scheduler, OnScheduler);
            }
            Console.WriteLine($"Original bank {(bankB ? 'B' : 'A')} restarted UCOM after heartbeat loss without rebooting");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuUCOMFrameErrorRecovery(this IMachine machine, bool bankB)
        {
            Environment.ExitCode = 1;
            var (resetVector, scheduler) = BootAddresses(bankB);
            var (echoDispatch, receiverStateSlot) = ReceiverAddresses(bankB);
            const ulong address = 0x4001f000;
            const long interrupts = 4, control = 0x10, status = 0x14, receiveData = 0x3c;
            const uint uartMode = 1, receiveEnable = 1u << 5, receiveInterrupt = 1u << 2, frameError = 1u << 8;
            const uint dataReady = 1u << 2, bufferLocked = 1u << 9;
            const uint baselineEcho = 0x01234567, recoveryEcho = 0x89abcdef;
            const uint receiveBatchSize = 32;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var uart = (YuntuLINFlexD)machine["sysbus.socUart"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            var bus = machine.SystemBus;
            var sent = new List<byte>();
            var received = new List<byte>();
            var peer = new YuntuUCOMPeer(SendByte);
            var boots = 0;
            var schedulerEntries = 0;
            ulong lastDataRead = 0;
            uint? parsedEcho = null;

            void ObserveReset(ICpuSupportingGdb _, ulong __) => boots++;

            void ObserveScheduler(ICpuSupportingGdb _, ulong __) => schedulerEntries++;

            void ObserveEchoDispatch(ICpuSupportingGdb _, ulong __)
            {
                var message = cpu.GetRegister(0).RawValue;
                parsedEcho = BitConverter.ToUInt32(bus.ReadBytes(message + 3, 4), 0);
            }

            void SendByte(byte value)
            {
                sent.Add(value);
                DriveByte(machine, gpio, value);
            }

            byte ObserveReceiveData(byte value, long offset)
            {
                if(offset == receiveData && FromDriver())
                {
                    received.Add(value);
                    lastDataRead = machine.ClockSource.CurrentValue.Ticks;
                }
                return value;
            }

            bool FromDriver() => bus.TryGetTransactionInitiator(out var initiator) && ReferenceEquals(initiator, cpu)
                && (cpu.CPSR.RawValue & 0x1ff) == 16 + 164; // LINFlexD4 exception number.

            gpio.OnGPIO(14, true);
            cpu.AddHook(resetVector, ObserveReset);
            cpu.AddHook(scheduler, ObserveScheduler);
            cpu.AddHook(echoDispatch, ObserveEchoDispatch);
            using var decoder = new YuntuUCOMWire(machine, peer.Receive);
            try
            {
                peer.Connect(decoder);
                Expect(boots == 1 && schedulerEntries == 1, "the fault starts in the first boot");
                Expect(ReceiveArmed(), "the original UCOM IRQ receiver is armed before the fault");
                bus.SetHookAfterPeripheralRead<byte>(uart, ObserveReceiveData);
                CheckReceive(baselineEcho, "before FEF");

                CheckFramingError();
                CheckReceive(recoveryEcho, "after FEF");
                Expect(boots == 1 && schedulerEntries == 1, "UCOM reception recovers without a firmware restart");
            }
            finally
            {
                bus.SetHookAfterPeripheralRead<byte>(uart, null);
                cpu.RemoveHook(resetVector, ObserveReset);
                cpu.RemoveHook(scheduler, ObserveScheduler);
                cpu.RemoveHook(echoDispatch, ObserveEchoDispatch);
            }
            Console.WriteLine($"Original bank {(bankB ? 'B' : 'A')} re-armed UCOM reception after a framing error");
            Environment.ExitCode = 0;

            bool ReceiveArmed() => (bus.ReadDoubleWord(address + control) & (uartMode | receiveEnable)) == (uartMode | receiveEnable)
                && (bus.ReadDoubleWord(address + interrupts) & (frameError | receiveInterrupt)) == (frameError | receiveInterrupt);

            void CheckFramingError()
            {
                const uint relevantFlags = frameError | dataReady | bufferLocked;
                var edges = new List<(bool High, ulong Time)>();
                var writes = new List<(long Offset, uint Bits, bool IRQ)>();
                var receiverStates = new List<bool>();
                ulong? errorRead = null, readyRead = null;
                void OnIRQ(bool high) => edges.Add((high, machine.ClockSource.CurrentValue.Ticks));
                uint OnRead(uint value, long offset)
                {
                    if(!FromDriver()) return value;
                    if(offset == control) receiverStates.Add((value & receiveEnable) != 0);
                    if(offset != status) return value;
                    var flags = value & relevantFlags;
                    if(flags == relevantFlags) errorRead ??= machine.ClockSource.CurrentValue.Ticks;
                    if(flags == (dataReady | bufferLocked)) readyRead ??= machine.ClockSource.CurrentValue.Ticks;
                    return value;
                }
                uint OnWrite(uint value, long offset)
                {
                    if(!FromDriver()) return value;
                    var mask = offset switch
                    {
                        interrupts => receiveInterrupt | frameError,
                        control => receiveEnable,
                        status => uint.MaxValue,
                        _ => 0u,
                    };
                    if(mask != 0) writes.Add((offset, value & mask, uart.IRQ.IsSet));
                    return value;
                }

                received.Clear();
                uart.IRQ.AddStateChangedHook(OnIRQ);
                bus.SetHookAfterPeripheralRead<uint>(uart, OnRead);
                bus.SetHookBeforePeripheralWrite<uint>(uart, OnWrite);
                try
                {
                    gpio.OnGPIO(14, false);
                    EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(104 * BitNanoseconds));
                    gpio.OnGPIO(14, true);
                    peer.RunFor(1_000);
                }
                finally
                {
                    bus.SetHookBeforePeripheralWrite<uint>(uart, null);
                    bus.SetHookAfterPeripheralRead<uint>(uart, null);
                    uart.IRQ.RemoveStateChangedHook(OnIRQ);
                }

                // Clearing FEF leaves DRF pending. Masking DRIE lowers IRQ164 until the driver re-arms it.
                Expect(writes.SequenceEqual(new[] {
                    (status, frameError, true), (interrupts, frameError, true),
                    (control, 0u, false), (control, receiveEnable, false), (interrupts, frameError | receiveInterrupt, false),
                    (status, dataReady, true), (status, bufferLocked, false),
                }), $"unexpected LINFlexD4 recovery writes (offset, bits, IRQ): {string.Join(", ", writes)}");
                Expect(receiverStates.SequenceEqual(new[] { true, false }),
                    $"the original driver must see RXEN clear before re-enabling it, observed {string.Join(", ", receiverStates)}");
                Expect(received.Count == 1 && received[0] == 0 && ReceiveArmed()
                    && (bus.ReadDoubleWord(address + status) & relevantFlags) == 0,
                    "the original driver drains the single zero byte from the malformed frame and leaves RX armed");
                Expect(edges.Count == 4 && edges[0].High && !edges[1].High && edges[2].High && !edges[3].High
                    && edges[0].Time < errorRead && errorRead < edges[1].Time && edges[1].Time < edges[2].Time
                    && edges[2].Time < readyRead && readyRead < lastDataRead && lastDataRead < edges[3].Time,
                    $"IRQ164 service order: edges={string.Join(", ", edges)}, FEF={errorRead}, DRF={readyRead}, DATA4={lastDataRead}");
            }

            void CheckReceive(uint payload, string phase)
            {
                sent.Clear();
                received.Clear();
                var requestStart = peer.NextByte(decoder);
                peer.SendEcho(payload);
                peer.RunFor(1_000);
                var state = bus.ReadDoubleWord(receiverStateSlot);
                var remaining = bus.ReadDoubleWord(state + 0x0c);
                Expect(remaining is > 0 and <= receiveBatchSize, $"the original receiver has a valid batch count {phase}, observed {remaining}");
                if(remaining < receiveBatchSize)
                {
                    // The original driver publishes the last bytes to the parser only at batch completion.
                    Expect(parsedEcho != payload, $"the incomplete receiver batch holds the frame tail {phase}");
                    for(var index = 0; index < remaining; index++)
                    {
                        SendByte(0);
                    }
                    peer.RunFor(10_000);
                }
                Expect(sent.SequenceEqual(received), $"the original driver reads the frame byte for byte {phase}, "
                    + $"sent={Convert.ToHexString(sent.ToArray())}, received={Convert.ToHexString(received.ToArray())}");
                Expect(parsedEcho == payload, $"the original parser dispatches the CRC-valid F301 after batch completion {phase}, observed {parsedEcho:x8}");
                peer.RunFor(20_000);
                Expect(peer.EchoReply == payload && peer.EchoFrameStart >= requestStart,
                    $"the firmware returns a fresh CRC-valid 7301 echo {phase}, observed {peer.EchoReply:x8}");
            }
        }

        public static void CheckYuntuIviOffAfterQuietNetworkRelease(this IMachine machine, bool bankB, bool acknowledge)
        {
            const int readyE = 8, readyBFirst = 5, readyBSecond = 4, powerInput = 9, powerOutput = 11;
            const long pinInput = 0x10;
            const uint timeoutTicks = 200;
            const ulong backlightDuty = 0x1ffffc0a;
            var (onComplete, powerRequest, timerStarted, waiting, ready, timeout, offComplete) = bankB
                ? (0x1edecu, 0x1d84eu, 0x1ed48u, 0x1edc0u, 0x1ed9cu, 0x1edb4u, 0x1ecf0u)
                : (0x1f6c8u, 0x1e12au, 0x1f624u, 0x1f69cu, 0x1f678u, 0x1f690u, 0x1f5ccu);
            var (networkState, backlightPermission, pmState, iviState, offTimer, rtosTicks) = bankB
                ? (0x1fff1b20UL, 0x1fff7521UL, 0x1fff453cUL, 0x1fff4550UL, 0x1fff44d0UL, 0x1fffa020UL)
                : (0x1fff1b2cUL, 0x1fff7531UL, 0x1fff454cUL, 0x1fff4560UL, 0x1fff44e0UL, 0x1fffa048UL);
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var uart = (YuntuLINFlexD)machine["sysbus.socUart"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var gpioB = (YuntuGPIO)machine["sysbus.gpiob"];
            var gpioC = (YuntuGPIO)machine["sysbus.gpioc"];
            var gpioE = (YuntuGPIO)machine["sysbus.gpioe"];
            var peer = new YuntuUCOMPeer(value => DriveByte(machine, gpioC, value));
            var states = new List<byte>();
            var pendingInputs = new List<uint>();
            var poweredOn = false;
            var released = false;
            uint? inputsAtAcknowledgement = null, inputsAtTimeout = null;
            bool? powerOutputAtFinish = null;
            byte? permissionAtRequest = null;
            ushort? dutyAtRequest = null, timerStart = null;
            uint? waitingAt = null, acknowledgedAt = null, timedOutAt = null;
            uint ElapsedTicks() => bus.ReadDoubleWord(rtosTicks) - timerStart.Value;
            uint PendingInputs()
            {
                var portE = gpioE.ReadDoubleWord(pinInput);
                var portB = gpioB.ReadDoubleWord(pinInput);
                return ((portE & (1u << readyE)) != 0 ? 1u : 0)
                    | ((portB & (1u << readyBFirst)) != 0 ? 2u : 0)
                    | ((portB & (1u << readyBSecond)) != 0 ? 4u : 0);
            }

            var hooks = new (uint Address, CpuAddressHook Observe)[]
            {
                (onComplete, (_, _) => poweredOn = true),
                (powerRequest, (_, _) =>
                {
                    if(released && !permissionAtRequest.HasValue)
                    {
                        permissionAtRequest = bus.ReadByte(backlightPermission);
                        dutyAtRequest = bus.ReadWord(backlightDuty);
                    }
                }),
                (timerStarted, (_, _) =>
                {
                    if(released && !timerStart.HasValue)
                    {
                        timerStart = bus.ReadWord(offTimer);
                        gpioB.OnGPIO(readyBSecond, acknowledge);
                        gpioB.OnGPIO(readyBFirst, acknowledge);
                        gpioE.OnGPIO(readyE, true);
                    }
                }),
                (waiting, (_, _) =>
                {
                    if(!timerStart.HasValue)
                    {
                        return;
                    }
                    waitingAt ??= ElapsedTicks();
                    var inputs = PendingInputs();
                    if(!acknowledge || inputs == 0 || pendingInputs.Contains(inputs))
                    {
                        return;
                    }
                    pendingInputs.Add(inputs);
                    // Release a line only after the original firmware has observed the current combination.
                    machine.ScheduleAction(TimeInterval.FromMilliseconds(1), _ =>
                    {
                        switch(inputs)
                        {
                            case 7: gpioE.OnGPIO(readyE, false); break;
                            case 6: gpioB.OnGPIO(readyBFirst, false); break;
                            case 4: gpioB.OnGPIO(readyBSecond, false); break;
                        }
                    });
                }),
                (ready, (_, _) =>
                {
                    if(timerStart.HasValue)
                    {
                        acknowledgedAt = ElapsedTicks();
                        inputsAtAcknowledgement = PendingInputs();
                    }
                }),
                (timeout, (_, _) =>
                {
                    if(timerStart.HasValue)
                    {
                        timedOutAt = ElapsedTicks();
                        inputsAtTimeout = PendingInputs();
                    }
                }),
                (offComplete, (_, _) =>
                {
                    if(timerStart.HasValue)
                    {
                        powerOutputAtFinish = gpioA.IsDrivingHigh(powerOutput);
                    }
                }),
            };

            Environment.ExitCode = 1;
            gpioC.OnGPIO(14, true);
            gpioE.OnGPIO(powerInput, false);
            uart.CharReceived += peer.Receive;
            foreach(var hook in hooks)
            {
                cpu.AddHook(hook.Address, hook.Observe);
            }
            try
            {
                peer.Connect();
                for(var poll = 0; poll < 10 && (!poweredOn || bus.ReadByte(networkState) != 3); poll++)
                {
                    peer.RunFor(100_000);
                }
                var state = bus.ReadByte(networkState);
                var powerOutputBeforeRelease = gpioA.IsDrivingHigh(powerOutput);
                Expect(poweredOn && powerOutputBeforeRelease && state == 3,
                    $"Ivi On and active network service preceded PE9 release, on={poweredOn}, " +
                    $"PA11={powerOutputBeforeRelease}, NM={state}, PC={cpu.PC}");
                states.Add(state);

                released = true;
                gpioE.OnGPIO(powerInput, true);
                for(var poll = 0; poll < 50 && !powerOutputAtFinish.HasValue; poll++)
                {
                    peer.RunFor(100_000);
                    state = bus.ReadByte(networkState);
                    if(state != states[states.Count - 1])
                    {
                        states.Add(state);
                    }
                }

                var sequence = string.Join(",", states);
                var trace = $"NM={sequence}, duty at request={dutyAtRequest}, permission at request={permissionAtRequest}, " +
                    $"current duty={bus.ReadWord(backlightDuty)}, permission={bus.ReadByte(backlightPermission)}, " +
                    $"PM=0x{bus.ReadDoubleWord(pmState):x}, IVI=0x{bus.ReadDoubleWord(iviState):x}, " +
                    $"timer={timerStart}, wait={waitingAt}, ack={acknowledgedAt}, timeout={timedOutAt}, " +
                    $"pending inputs={string.Join(",", pendingInputs)}, acknowledgement inputs={inputsAtAcknowledgement}, " +
                    $"timeout inputs={inputsAtTimeout}, PA11 at finish={powerOutputAtFinish}, PC={cpu.PC}";
                Expect(sequence == "3,4,5,1", $"the released network became idle without incoming NM traffic, {trace}");
                Expect(permissionAtRequest == 1 && dutyAtRequest == 0,
                    $"the power task observed zero backlight duty before requesting shutdown, {trace}");
                Expect(peer.PowerOffRequested, $"the firmware sent a CRC-valid UCOM PowerControl shutdown request, {trace}");
                Expect(waitingAt < timeoutTicks && powerOutputAtFinish == false,
                    $"Ivi Off waited for the readiness inputs and completed with PA11 low, {trace}");
                Expect(acknowledge ? acknowledgedAt < timeoutTicks && !timedOutAt.HasValue
                    && inputsAtAcknowledgement == 0 && pendingInputs.SequenceEqual(new uint[] { 7, 6, 4 })
                    : timedOutAt >= timeoutTicks && inputsAtTimeout == 1 && !acknowledgedAt.HasValue,
                    $"Ivi Off required all readiness inputs low or the expiration of the timeout, {trace}");
            }
            finally
            {
                uart.CharReceived -= peer.Receive;
                foreach(var hook in hooks)
                {
                    cpu.RemoveHook(hook.Address, hook.Observe);
                }
            }
            var path = acknowledge ? "PE8/PB5/PB4 acknowledgement" : "PE8 timeout";
            Console.WriteLine($"Original firmware completed Ivi Off after quiet network release and {path}");
            Environment.ExitCode = 0;
        }
    }
}
