using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.I2C;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuI2CAddressDMATests
    {
        public static void CheckYuntuI2C2AddressAndDataDMA(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong i2c2 = 0x40025000, dma = 0x40008000;
            const ulong slaveControl = i2c2 + 0x100, slaveStatus = i2c2 + 0x10c, slaveInterrupts = i2c2 + 0x110;
            const ulong slaveData = i2c2 + 0x114, slaveAddress = i2c2 + 0x11c;
            const ulong i2cClock = 0x4007d094, gpioClock = 0x4007d044, dmaClock = 0x4007d020, gpioInput = 0x40011010;
            const int sda = 6, scl = 7, dmaChannel = 3;
            const ulong sdaMux = 0x40012018, sclMux = 0x4001201c;
            const uint clockEnabled = 1, softwareReset = 2, slaveEnabled = 1, i2cFunction = 5u << 8;
            const uint addressInData = 1u << 20, receiveDMA = 1u << 28;
            const uint receiveReady = 1, addressValid = 1u << 3, stop = 1u << 4, busy = 1u << 16;
            const ulong requestEnable = dma + 0x18, requestStatus = dma + 0x1c, done = dma + 0x24;
            const ulong requestMux = dma + 0x40 + dmaChannel, descriptor = dma + 0x400 + 0x20 * dmaChannel;
            const uint channelBit = 1u << dmaChannel, destination = 0x20002000, iterations = 3;
            const byte i2c2ReceiveRequest = 70, writeAddress = 0x54, payload = 0xd3, canary = 0xa5;
            var bus = machine.SystemBus;
            var portA = (YuntuGPIO)machine["sysbus.gpioa"];
            var target = (YuntuI2C)machine["sysbus.i2c2"];

            bus.WriteDoubleWord(i2cClock, clockEnabled | softwareReset);
            bus.WriteDoubleWord(i2cClock, clockEnabled); // Unfiltered target shifts using the external SCL.
            bus.WriteDoubleWord(gpioClock, clockEnabled);
            bus.WriteDoubleWord(dmaClock, clockEnabled | softwareReset);
            bus.WriteDoubleWord(dmaClock, clockEnabled);
            portA.OnGPIO(sda, true);
            portA.OnGPIO(scl, true);
            bus.WriteDoubleWord(sdaMux, i2cFunction);
            bus.WriteDoubleWord(sclMux, i2cFunction);

            try
            {
                bus.WriteDoubleWord(slaveAddress, writeAddress);
                bus.WriteDoubleWord(slaveInterrupts, addressValid | stop);
                bus.WriteDoubleWord(slaveControl, slaveEnabled | addressInData | receiveDMA);
                for(uint index = 0; index < iterations; index++)
                {
                    bus.WriteByte(destination + index, canary);
                }

                bus.WriteByte(requestMux, i2c2ReceiveRequest);
                bus.WriteDoubleWord(descriptor, (uint)slaveData);
                bus.WriteDoubleWord(descriptor + 4, 0); // Fixed byte source, no address increment.
                bus.WriteDoubleWord(descriptor + 8, 1);
                bus.WriteDoubleWord(descriptor + 0x10, destination);
                bus.WriteDoubleWord(descriptor + 0x14, (iterations << 16) | 1);
                bus.WriteDoubleWord(descriptor + 0x1c, (iterations << 16) | 0x8008);
                bus.WriteDoubleWord(requestEnable, channelBit);

                portA.OnGPIO(sda, false); // START.
                ClockByteAndAck(writeAddress);
                Equal(addressValid, bus.ReadDoubleWord(slaveStatus) & (addressValid | receiveReady | stop),
                    "The matched address remains pending without a byte in the receive buffer");
                Expect(target.SlaveIRQ.IsSet, "ADDRIE reports the pending address");
                Equal(0, bus.ReadDoubleWord(requestStatus) & channelBit, "A pending address alone does not assert I2C2 RX DMA");
                Equal(iterations, RemainingIterations(), "The address alone does not advance the armed DMA descriptor");
                Equal(canary, bus.ReadByte(destination), "DMA leaves SRAM untouched during the address phase");

                bus.WriteDoubleWord(requestEnable, 0);
                ClockByteAndAck(payload);
                Equal(addressValid | receiveReady, bus.ReadDoubleWord(slaveStatus) & (addressValid | receiveReady),
                    "The unread address and first received data byte coexist");
                Equal(channelBit, bus.ReadDoubleWord(requestStatus) & channelBit, "DMAMUX source 70 reports the I2C2 receive data request");
                bus.WriteDoubleWord(requestEnable, channelBit);
                RunForDMA();
                Equal(writeAddress, bus.ReadByte(destination), "The first SDATA DMA read returns the unread address with RXCFG set");
                Equal(payload, bus.ReadByte(destination + 1), "The second SDATA DMA read returns the first received data byte");
                Equal(0, bus.ReadDoubleWord(slaveStatus) & (addressValid | receiveReady), "The two reads clear ADDRIF and RXIF");
                Expect(!target.SlaveIRQ.IsSet, "Consuming the address clears its interrupt");
                Equal(0, bus.ReadDoubleWord(requestStatus) & channelBit, "Draining the receive buffer drops the DMA request");

                portA.OnGPIO(sda, false);
                portA.OnGPIO(scl, true);
                portA.OnGPIO(sda, true); // STOP.
                RunForDMA();
                Equal(stop, bus.ReadDoubleWord(slaveStatus) & (stop | busy), "STOP releases the addressed target and latches STOPIF");
                Expect(target.SlaveIRQ.IsSet, "STOPIE reports the completed transaction");
                Equal(1, RemainingIterations(), "STOP leaves the third iteration armed without a data request");
                Equal(0, bus.ReadDoubleWord(done) & channelBit, "No third DMA transfer completes the descriptor");
                Equal(canary, bus.ReadByte(destination + 2), "STOP leaves the third destination byte untouched");
                Console.WriteLine("I2C2 RX DMA source 70 transfers the pending address before the received data byte");
                Environment.ExitCode = 0;
            }
            finally
            {
                bus.WriteDoubleWord(requestEnable, 0);
                bus.WriteDoubleWord(slaveControl, 0);
                portA.ReleaseExternalInput(sda);
                portA.ReleaseExternalInput(scl);
            }

            uint RemainingIterations() => bus.ReadDoubleWord(descriptor + 0x14) >> 16;

            void ClockByteAndAck(byte value)
            {
                for(var bit = 7; bit >= 0; bit--)
                {
                    portA.OnGPIO(scl, false);
                    portA.OnGPIO(sda, (value & (1 << bit)) != 0);
                    portA.OnGPIO(scl, true);
                }
                portA.OnGPIO(scl, false);
                portA.OnGPIO(sda, true);
                portA.OnGPIO(scl, true);
                const uint pinLevels = (1u << scl) | (1u << sda);
                Equal(1u << scl, bus.ReadDoubleWord(gpioInput) & pinLevels, "The I2C2 target acknowledges on PA6 while SCL is high");
                portA.OnGPIO(scl, false);
            }

            static void RunForDMA() => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(1));
        }

        private static void Equal(uint expected, uint actual, string message)
            => Expect(expected == actual, $"{message}. Expected 0x{expected:x}, got 0x{actual:x}");

        private static void Expect(bool condition, string message)
        {
            if(!condition)
            {
                throw new RecoverableException(message);
            }
        }
    }
}
