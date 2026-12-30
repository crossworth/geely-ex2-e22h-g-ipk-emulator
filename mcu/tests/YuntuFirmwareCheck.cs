using System;
using System.Diagnostics;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuBootProbe
    {
        public static void CheckYuntuBootProbe(this IMachine machine, bool bankB, uint durationMs, bool requireScheduler, bool benchmark)
        {
            Environment.ExitCode = 1;
            if(durationMs == 0)
            {
                throw new RecoverableException("The boot probe needs a positive duration");
            }
            var bank = bankB ? 'B' : 'A';
            var cpu = (CortexM)machine["sysbus.cpu"];
            var emulation = EmulationManager.Instance.CurrentEmulation;
            var duration = TimeInterval.FromMilliseconds(durationMs);
            var resetSP = machine.SystemBus.ReadDoubleWord(0);
            var resetPC = machine.SystemBus.ReadDoubleWord(4);
            var scheduler = Scheduler(bankB);
            var reached = false;
            void OnScheduler(ICpuSupportingGdb _, ulong __) => reached = true;

            var watch = new Stopwatch();
            cpu.AddHook(scheduler, OnScheduler);
            try
            {
                cpu.IsHalted = false;
                watch.Start();
                emulation.RunFor(duration);
                watch.Stop();
            }
            finally
            {
                cpu.RemoveHook(scheduler, OnScheduler);
                cpu.IsHalted = true;
            }

            Console.WriteLine($"IPK_BOOT Bank {bank} reset PC=0x{resetPC:x} SP=0x{resetSP:x}");
            Console.WriteLine($"IPK_BOOT After {durationMs} ms of simulated time, PC=0x{cpu.PC.RawValue:x} SP=0x{cpu.SP.RawValue:x}");
            if(reached)
            {
                Console.WriteLine("IPK_BOOT Original FreeRTOS scheduler reached");
            }
            else if(requireScheduler)
            {
                throw new RecoverableException($"Original FreeRTOS scheduler was not reached on bank {bank} within {durationMs} ms of simulated time.");
            }
            if(benchmark)
            {
                var seconds = watch.Elapsed.TotalSeconds;
                Console.WriteLine(FormattableString.Invariant($"IPK_BOOT Wall time {seconds:F3} s, {durationMs / 1000.0 / seconds:F2}x real time"));
            }
            Environment.ExitCode = 0;
        }

        internal static uint Scheduler(bool bankB) => bankB ? 0x51220u : 0x52484u;
    }

    // Record outcomes inside CPU hooks and report them on the monitor thread after RunFor returns.
    internal sealed class YuntuFirmwareCheck
    {
        public YuntuFirmwareCheck(IMachine machine)
        {
            Environment.ExitCode = 1;
            this.machine = machine;
            cpu = (CortexM)machine["sysbus.cpu"];
        }

        public void Fail(string reason) => failure ??= reason;

        public void Pass(string message) => success ??= message;

        public void Verify(Action check, string message)
        {
            try
            {
                check();
                Pass(message);
            }
            catch(RecoverableException error)
            {
                Fail(error.Message);
            }
        }

        public void Run(int expectedResets = 1)
        {
            const uint stepMs = 100;
            var timeoutMs = 8_000 * expectedResets;
            var emulation = EmulationManager.Instance.CurrentEmulation;
            var resets = 0;
            void OnReset(IMachine _) => resets++;
            machine.MachineReset += OnReset;
            cpu.IsHalted = false;
            cpu.TimeHandle.Enabled = true;
            try
            {
                for(var elapsed = 0u; elapsed < timeoutMs; elapsed += stepMs)
                {
                    emulation.RunFor(TimeInterval.FromMilliseconds(stepMs));
                    if(failure != null)
                    {
                        throw new RecoverableException(failure);
                    }
                    // An extra reset can occur in the same slice as the final successful hook.
                    if(resets > expectedResets || (success != null && resets != expectedResets))
                    {
                        throw new RecoverableException($"Firmware reset count: expected {expectedResets}, observed {resets}");
                    }
                    if(success != null)
                    {
                        Console.WriteLine(success);
                        Environment.ExitCode = 0;
                        return;
                    }
                }
                throw new RecoverableException($"Firmware check timed out after {timeoutMs} virtual ms (PC=0x{cpu.PC.RawValue:x})");
            }
            finally
            {
                machine.MachineReset -= OnReset;
                cpu.IsHalted = true;
            }
        }

        private readonly IMachine machine;
        private readonly CortexM cpu;
        private string success, failure;
    }
}
