using System;
using System.Collections.Generic;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuClockRuntimeTests
    {
        public static void CheckYuntuClockRuntime(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var quantum = TimeInterval.FromTicks(100_000);
            using var time = new MasterTimeSource
            {
                Quantum = quantum,
                AdvanceImmediately = true
            };
            var steps = new List<(string Name, ulong Ticks)>();
            time.ExecuteInNearestSyncedState(stamp => steps.Add(("initial", stamp.TimeElapsed.Ticks)));
            var canceled = time.ExecuteInNearestSyncedState(stamp => steps.Add(("canceled", stamp.TimeElapsed.Ticks)));
            if(!canceled.HasValue || !time.CancelActionToExecuteInSyncedState(canceled.Value))
            {
                throw new RecoverableException("Could not cancel the queued action");
            }

            time.SyncHook += step =>
            {
                steps.Add(("hook", step.Ticks));
                if(step.Ticks != quantum.Ticks)
                {
                    return;
                }
                var immediate = time.ExecuteInNearestSyncedState(stamp => steps.Add(("immediate", stamp.TimeElapsed.Ticks)), true);
                if(immediate.HasValue)
                {
                    throw new RecoverableException("The sync hook queued an immediate action");
                }
                // The previous sync point drained the queue. Work added here must still run at this sync point.
                time.ExecuteInNearestSyncedState(stamp =>
                {
                    steps.Add(("first", stamp.TimeElapsed.Ticks));
                    time.ExecuteInNearestSyncedState(next => steps.Add(("nested", next.TimeElapsed.Ticks)));
                });
                time.ExecuteInNearestSyncedState(stamp => steps.Add(("second", stamp.TimeElapsed.Ticks)));
                time.ExecuteInSyncedState(stamp => steps.Add(("future", stamp.TimeElapsed.Ticks)),
                    new TimeStamp(TimeInterval.FromTicks(400_000), time.Domain));
            };
            time.Run(7);
            var nextSync = time.ExecuteInNearestSyncedState(stamp => steps.Add(("outside", stamp.TimeElapsed.Ticks)), true);
            if(!nextSync.HasValue)
            {
                throw new RecoverableException("An empty queue left the sync thread flag set outside the sync phase");
            }
            time.Run(1);

            var expected = new (string, ulong)[]
            {
                ("hook", 0), ("initial", 0),
                ("hook", 100_000), ("immediate", 100_000), ("first", 100_000), ("second", 100_000),
                ("hook", 200_000), ("nested", 200_000),
                ("hook", 300_000), ("hook", 400_000), ("future", 400_000),
                ("hook", 500_000), ("hook", 600_000), ("hook", 700_000), ("outside", 700_000)
            };
            if(time.NumberOfSyncPoints != 8 || !steps.SequenceEqual(expected))
            {
                throw new RecoverableException($"Unexpected order across {time.NumberOfSyncPoints} sync points: {string.Join(", ", steps)}");
            }
            Console.WriteLine("Clock runtime sync order verified");
            Environment.ExitCode = 0;
        }
    }
}
