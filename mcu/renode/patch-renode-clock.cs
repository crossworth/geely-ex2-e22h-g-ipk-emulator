using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class PatchRenodeClock
{
    public static void Main(string[] args)
    {
        if (args.Length != 2)
        {
            throw new ArgumentException("Usage: patch-renode-clock <Infrastructure.dll> <output>");
        }

        string input = Path.GetFullPath(args[0]);
        string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(input))).ToLowerInvariant();
        if (digest != OriginalAssemblyDigest)
        {
            throw new InvalidDataException("Expected the Renode 1.17.1 build from 2026-11-23.");
        }

        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(input));
        using var assembly = AssemblyDefinition.ReadAssembly(input, new ReaderParameters { AssemblyResolver = resolver });
        using var migrant = AssemblyDefinition.ReadAssembly(Path.Combine(Path.GetDirectoryName(input), "Migrant.dll"));
        ReuseCallbackList(assembly.MainModule, migrant.MainModule.GetType("Antmicro.Migrant.TransientAttribute"));
        SkipEmptyDelayedActions(assembly.MainModule);
        AllowDebugMonitorToPendWhileActive(assembly.MainModule);
        PreserveRepeatedStackingFault(assembly.MainModule);
        AddDebugInterruptMask(assembly.MainModule);
        using var output = File.Open(args[1], FileMode.CreateNew, FileAccess.Write);
        assembly.Write(output);
    }

    private static void ReuseCallbackList(ModuleDefinition module, TypeDefinition transientAttribute)
    {
        var clock = module.GetType("Antmicro.Renode.Time.BaseClockSource");
        var advance = clock.Methods.Single(method => method.Name == "AdvanceInner");
        var body = advance.Body;
        var il = body.GetILProcessor();
        var allocation = body.Instructions.Single(instruction => instruction.OpCode == OpCodes.Newobj);
        var listConstructor = (MethodReference)allocation.Operand;
        var local = body.Variables[2];
        var store = allocation.Next;
        if (!body.InitLocals || store.OpCode != OpCodes.Stloc_2 ||
            listConstructor.DeclaringType.FullName != local.VariableType.FullName)
        {
            throw new InvalidDataException("Unexpected callback list.");
        }

        // Scratch callbacks belong to the outer clock update and never enter a snapshot.
        var listField = new FieldDefinition("alreadyRunHandlers", FieldAttributes.Private, local.VariableType);
        var transient = transientAttribute.Methods.Single(method => method.IsConstructor && !method.HasParameters);
        listField.CustomAttributes.Add(new CustomAttribute(module.ImportReference(transient)));
        clock.Fields.Add(listField);
        var clear = new MethodReference("Clear", module.TypeSystem.Void, local.VariableType) { HasThis = true };

        // Keep the original list local null for nested updates and early returns.
        allocation.OpCode = OpCodes.Ldarg_0;
        allocation.Operand = null;
        InsertAfter(il, allocation,
            Instruction.Create(OpCodes.Ldfld, listField),
            Instruction.Create(OpCodes.Dup),
            Instruction.Create(OpCodes.Brtrue, store),
            Instruction.Create(OpCodes.Pop),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Newobj, listConstructor),
            Instruction.Create(OpCodes.Stfld, listField),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, listField));

        // Clear before the existing lock release, including when a callback throws.
        var cleanup = body.ExceptionHandlers.Single(handler => handler.HandlerType == ExceptionHandlerType.Finally);
        var release = cleanup.HandlerStart;
        if (cleanup.TryEnd != release)
        {
            throw new InvalidDataException("Unexpected clock lock cleanup.");
        }
        var cleanupStart = Instruction.Create(OpCodes.Ldloc, local);
        var cleanupInstructions = new[]
        {
            cleanupStart,
            Instruction.Create(OpCodes.Brfalse, release),
            Instruction.Create(OpCodes.Ldloc, local),
            Instruction.Create(OpCodes.Callvirt, clear),
        };
        foreach (var instruction in cleanupInstructions)
        {
            il.InsertBefore(release, instruction);
        }
        cleanup.TryEnd = cleanup.HandlerStart = cleanupStart;

        foreach (var instruction in body.Instructions)
        {
            if (instruction.OpCode == OpCodes.Br_S) instruction.OpCode = OpCodes.Br;
            if (instruction.OpCode == OpCodes.Brtrue_S) instruction.OpCode = OpCodes.Brtrue;
            if (instruction.OpCode == OpCodes.Brfalse_S) instruction.OpCode = OpCodes.Brfalse;
            if (instruction.OpCode == OpCodes.Leave_S) instruction.OpCode = OpCodes.Leave;
        }
    }

    private static void SkipEmptyDelayedActions(ModuleDefinition module)
    {
        var timeSource = module.GetType("Antmicro.Renode.Time.TimeSourceBase");
        var sync = timeSource.Methods.Single(method => method.Name == "ExecuteSyncPhase");
        var delayedActions = timeSource.Fields.Single(field => field.Name == "delayedActions");
        var body = sync.Body;
        var instructions = body.Instructions;
        var loadQueue = instructions.Last(instruction => instruction.OpCode == OpCodes.Ldfld &&
                                                        instruction.Operand == delayedActions);
        var inspectQueue = loadQueue.Previous;
        var finishSync = instructions.Last(instruction => instruction.OpCode == OpCodes.Call &&
            instruction.Operand is MethodReference target && target.Name == "set_IsOnSyncPhaseThread").Previous.Previous;
        if (inspectQueue.OpCode != OpCodes.Ldarg_0 || finishSync.OpCode != OpCodes.Ldarg_0 ||
            finishSync.Next.OpCode != OpCodes.Ldc_I4_0)
        {
            throw new InvalidDataException("Unexpected time-source sync phase.");
        }

        var getCount = new MethodReference("get_Count", module.TypeSystem.Int32, delayedActions.FieldType) { HasThis = true };
        var il = body.GetILProcessor();

        // SyncHook can enqueue work. Check afterwards while the queue lock is still held.
        // Leave runs the existing lock cleanup, then advances the sync-point bookkeeping.
        var skipCheck = new[]
        {
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, delayedActions),
            Instruction.Create(OpCodes.Callvirt, getCount),
            Instruction.Create(OpCodes.Brtrue, inspectQueue),
            Instruction.Create(OpCodes.Leave, finishSync),
        };
        foreach (var instruction in skipCheck)
        {
            il.InsertBefore(inspectQueue, instruction);
        }
    }

    private static void AllowDebugMonitorToPendWhileActive(ModuleDefinition module)
    {
        var nvic = module.GetType("Antmicro.Renode.Peripherals.IRQControllers.NVIC");
        var isSynchronous = nvic.Methods.Single(method => method.Name == "IsSynchronousException");
        var exception = nvic.NestedTypes.Single(type => type.Name == "SystemException");
        var debugMonitor = (int)exception.Fields.Single(field => field.Name == "DebugMonitor").Constant;
        var secureBank = (int)nvic.Fields.Single(field => field.Name == "BankedExcpSecureBit").Constant;
        var originalStart = isSynchronous.Body.Instructions[0];
        var il = isSynchronous.Body.GetILProcessor();

        // Explicit DEMCR.MON_PEND writes can pend exception 12 again in its handler.
        foreach(var instruction in new[]
        {
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldc_I4, ~secureBank),
            Instruction.Create(OpCodes.And),
            Instruction.Create(OpCodes.Ldc_I4, debugMonitor),
            Instruction.Create(OpCodes.Bne_Un, originalStart),
            Instruction.Create(OpCodes.Ldc_I4_0),
            Instruction.Create(OpCodes.Ret),
        })
        {
            il.InsertBefore(originalStart, instruction);
        }
    }

    private static void PreserveRepeatedStackingFault(ModuleDefinition module)
    {
        var nvic = module.GetType("Antmicro.Renode.Peripherals.IRQControllers.NVIC");
        var stacking = nvic.Methods.Single(method => method.Name == "SetPendingStackingFault");
        var pend = nvic.Methods.Single(method => method.Name == "SetPendingWithoutEscalation");
        var callers = nvic.Methods.Where(method => method.HasBody)
            .SelectMany(method => method.Body.Instructions.Where(i => i.Operand == pend)
                .Select(call => (method, call))).ToArray();
        var stackingCalls = callers.Where(site => site.method == stacking).ToArray();
        var guard = pend.Body.Instructions[0];
        if (callers.Length != 8 || stackingCalls.Length != 2 || stacking.Parameters[1].Name != "originalException" ||
            guard.OpCode != OpCodes.Ldarg_1 || guard.Next.Operand is not MethodReference test ||
            test.Name != "IsSynchronousException" || guard.Next.Next.OpCode != OpCodes.Brfalse_S ||
            guard.Next.Next.Operand is not Instruction enqueue || enqueue.Previous.OpCode != OpCodes.Ret)
        {
            throw new InvalidDataException("Unexpected NVIC stacking fault dispatch.");
        }

        // Renode acknowledges the original exception before stacking. Only the
        // non-preempting derived fault can pend that same already-active vector.
        pend.Parameters.Add(new ParameterDefinition("stackingException", ParameterAttributes.None, module.TypeSystem.Int32));
        foreach (var (method, call) in callers)
        {
            var argument = call == stackingCalls[1].call ? OpCodes.Ldarg_2 : OpCodes.Ldc_I4_M1;
            method.Body.GetILProcessor().InsertBefore(call, Instruction.Create(argument));
        }

        // Keep the normal pending queue, SEVONPEND and priority checks.
        var il = pend.Body.GetILProcessor();
        il.InsertBefore(guard, Instruction.Create(OpCodes.Ldarg_1));
        il.InsertBefore(guard, Instruction.Create(OpCodes.Ldarg_2));
        il.InsertBefore(guard, Instruction.Create(OpCodes.Beq, enqueue));
    }

    private static void AddDebugInterruptMask(ModuleDefinition module)
    {
        var nvic = module.GetType("Antmicro.Renode.Peripherals.IRQControllers.NVIC");
        var findPending = nvic.Methods.Single(method => method.Name == "FindPendingInterrupt");
        var exception = nvic.NestedTypes.Single(type => type.Name == "SystemException");
        var pendSv = (int)exception.Fields.Single(field => field.Name == "PendSV").Constant;
        var secureBank = (int)nvic.Fields.Single(field => field.Name == "BankedExcpSecureBit").Constant;
        var irqStates = nvic.Fields.Single(field => field.Name == "irqs");
        var body = findPending.Body;
        var il = body.GetILProcessor();
        var readCurrent = body.Instructions.Single(instruction => instruction.Operand is MethodReference method && method.Name == "get_Current");
        var moveNext = body.Instructions.Single(instruction => instruction.Operand is MethodReference method && method.Name == "MoveNext");
        var enterLoop = readCurrent.Previous.Previous;
        var nextCandidate = moveNext.Previous;
        var repeatLoop = moveNext.Next;
        var saveCandidate = readCurrent.Next;
        if (enterLoop.OpCode != OpCodes.Br_S || enterLoop.Operand != nextCandidate ||
            repeatLoop.OpCode != OpCodes.Brtrue_S || repeatLoop.Operand != readCurrent.Previous ||
            saveCandidate.OpCode != OpCodes.Stloc_S || saveCandidate.Operand is not VariableDefinition candidate ||
            candidate.VariableType.MetadataType != MetadataType.Int32)
        {
            throw new InvalidDataException("Unexpected NVIC pending candidate loop.");
        }

        var enter = body.Instructions.Single(instruction => instruction.Operand is MethodReference method &&
            method.DeclaringType.FullName == "System.Threading.Monitor" && method.Name == "Enter");
        var exit = body.Instructions.Single(instruction => instruction.Operand is MethodReference method &&
            method.DeclaringType.FullName == "System.Threading.Monitor" && method.Name == "Exit");
        var mask = new FieldDefinition("debugInterruptMask", FieldAttributes.Private, module.TypeSystem.Boolean);
        nvic.Fields.Add(mask);
        var applyMask = new VariableDefinition(module.TypeSystem.Boolean);
        body.Variables.Add(applyMask);
        InsertAfter(il, enter,
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, mask),
            Instruction.Create(OpCodes.Stloc, applyMask));

        // Filter candidate selection without changing enables, pending state or priorities.
        var inspectCandidate = saveCandidate.Next;
        enterLoop.OpCode = OpCodes.Br;
        repeatLoop.OpCode = OpCodes.Brtrue;
        InsertAfter(il, saveCandidate,
            Instruction.Create(OpCodes.Ldloc, applyMask),
            Instruction.Create(OpCodes.Brfalse, inspectCandidate),
            Instruction.Create(OpCodes.Ldloc, candidate),
            Instruction.Create(OpCodes.Ldc_I4, ~secureBank),
            Instruction.Create(OpCodes.And),
            Instruction.Create(OpCodes.Ldc_I4, pendSv),
            Instruction.Create(OpCodes.Bge_Un, nextCandidate));

        AddDebugInterruptMaskSetter(module, nvic, findPending, mask, irqStates, (MethodReference)enter.Operand, (MethodReference)exit.Operand);
    }

    private static void AddDebugInterruptMaskSetter(ModuleDefinition module, TypeDefinition nvic, MethodDefinition findPending,
        FieldDefinition mask, FieldDefinition irqStates, MethodReference enter, MethodReference exit)
    {
        var setter = new MethodDefinition("SetDebugInterruptMask", MethodAttributes.Public | MethodAttributes.HideBySig, module.TypeSystem.Void);
        setter.Parameters.Add(new ParameterDefinition("masked", ParameterAttributes.None, module.TypeSystem.Boolean));
        nvic.Methods.Add(setter);
        var body = setter.Body;
        body.InitLocals = true;
        var irqLock = new VariableDefinition(irqStates.FieldType);
        var lockTaken = new VariableDefinition(module.TypeSystem.Boolean);
        body.Variables.Add(irqLock);
        body.Variables.Add(lockTaken);

        var tryStart = Instruction.Create(OpCodes.Ldloc, irqLock);
        var finallyStart = Instruction.Create(OpCodes.Ldloc, lockTaken);
        var endFinally = Instruction.Create(OpCodes.Endfinally);
        var done = Instruction.Create(OpCodes.Ret);
        var leave = Instruction.Create(OpCodes.Leave, done);
        var il = body.GetILProcessor();
        foreach (var instruction in new[]
        {
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, irqStates),
            Instruction.Create(OpCodes.Stloc, irqLock),
            tryStart,
            Instruction.Create(OpCodes.Ldloca, lockTaken),
            Instruction.Create(OpCodes.Call, enter),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, mask),
            Instruction.Create(OpCodes.Ldarg_1),
            Instruction.Create(OpCodes.Beq, leave),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldarg_1),
            Instruction.Create(OpCodes.Stfld, mask),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, findPending),
            Instruction.Create(OpCodes.Pop),
            leave,
            finallyStart,
            Instruction.Create(OpCodes.Brfalse, endFinally),
            Instruction.Create(OpCodes.Ldloc, irqLock),
            Instruction.Create(OpCodes.Call, exit),
            endFinally,
            done,
        })
        {
            il.Append(instruction);
        }
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = done,
        });
    }

    private const string OriginalAssemblyDigest = "8aa0cc30d395e48a998778d34c7b3a91a2a4e755f38d9665505c178a6f226577";

    private static void InsertAfter(ILProcessor il, Instruction anchor, params Instruction[] instructions)
    {
        foreach (var instruction in instructions)
        {
            il.InsertAfter(anchor, instruction);
            anchor = instruction;
        }
    }
}
