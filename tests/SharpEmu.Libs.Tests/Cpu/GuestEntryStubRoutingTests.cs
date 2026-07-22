// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Core.Cpu.Native;
using System.Reflection;
using System.Reflection.Emit;
using Xunit;

namespace SharpEmu.Libs.Tests.Cpu;

// Guards the guest-entry routing introduced by #81 (cdee775) and silently reverted by
// the #216 merge (864cbb0), which left RunGuestEntryStub — and with it the whole
// NativeGuestExecutor pool — unreachable dead code for every build from 864cbb0 through
// v0.0.2-beta.4, and made SHARPEMU_DISABLE_NATIVE_GUEST_WORKERS inert (see #531).
//
// The routing cannot be observed behaviourally without a fully initialised backend,
// emitted executable stubs and real guest code, so these tests read the compiler-emitted
// IL of each entry method and check which callee it dispatches through. Roslyn never
// inlines across methods, so the call tokens are stable in Debug and Release alike.
public sealed class GuestEntryStubRoutingTests
{
    [Theory]
    [InlineData("ExecuteGuestThreadEntry")]
    [InlineData("ExecuteGuestContinuationEntry")]
    [InlineData("ExecuteEntry")]
    public void EntryMethod_DispatchesThroughRunGuestEntryStub(string methodName)
    {
        Assert.True(
            CountCallsTo(methodName, "RunGuestEntryStub") > 0,
            $"{methodName} must enter guest code through RunGuestEntryStub so the run lands on a " +
            "pooled native worker thread. Calling CallNativeEntry directly puts guest frames above " +
            "CLR-managed frames on a CLR-created thread, which is the UnmanagedCallersOnly fail-fast " +
            "the worker pool exists to prevent. The #216 merge reverted this at all three entry sites " +
            "and left the pool as dead code (#531). Route through RunGuestEntryStub instead — it owns " +
            "the inline CallNativeEntry fallback for hosts and configurations without workers.");
    }

    [Theory]
    [InlineData("ExecuteGuestThreadEntry")]
    [InlineData("ExecuteGuestContinuationEntry")]
    public void GuestThreadEntryMethod_DoesNotCallNativeEntryDirectly(string methodName)
    {
        Assert.True(
            CountCallsTo(methodName, "CallNativeEntry") == 0,
            $"{methodName} must not call CallNativeEntry directly. The inline entry path belongs to " +
            "RunGuestEntryStub, which uses it only when no native worker can be rented (non-Windows " +
            "hosts, SHARPEMU_DISABLE_NATIVE_GUEST_WORKERS=1, or worker creation failure). A direct " +
            "call here bypasses the pool unconditionally (#531).");
    }

    [Fact]
    public void ExecuteEntry_ReservesDirectNativeEntryForTheSentinelProbe()
    {
        // ExecuteEntry keeps one direct CallNativeEntry: the SHARPEMU_SENTINEL_PROBE diagnostic,
        // which deliberately jumps to the unresolved-import sentinel address rather than to guest
        // code. Anything beyond that is the guest entry dispatch escaping the worker pool again.
        Assert.True(
            CountCallsTo("ExecuteEntry", "CallNativeEntry") <= 1,
            "ExecuteEntry may call CallNativeEntry at most once, for the SHARPEMU_SENTINEL_PROBE " +
            "diagnostic. The guest entry dispatch itself must go through RunGuestEntryStub (#531).");
    }

    private static int CountCallsTo(string methodName, string calleeName)
    {
        var callees = EnumerateCallTargets(GetBackendMethod(methodName));
        return callees.Count(callee =>
            callee.Name == calleeName && callee.DeclaringType == typeof(DirectExecutionBackend));
    }

    private static MethodInfo GetBackendMethod(string methodName)
    {
        // Single() rather than GetMethod(): an added overload should fail loudly here instead of
        // silently leaving one of the entry paths unguarded.
        return typeof(DirectExecutionBackend)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Single(method =>
                method.Name == methodName && method.DeclaringType == typeof(DirectExecutionBackend));
    }

    // Walks the method body one instruction at a time, skipping each operand by its declared
    // width, and resolves the callee for every instruction carrying a method token. Reading the
    // operand widths is what keeps embedded token-sized constants from being mistaken for calls.
    private static List<MethodBase> EnumerateCallTargets(MethodInfo method)
    {
        var body = method.GetMethodBody()
            ?? throw new InvalidOperationException($"{method.Name} has no IL body to inspect.");
        var il = body.GetILAsByteArray()
            ?? throw new InvalidOperationException($"{method.Name} exposes no IL bytes.");

        var module = method.Module;
        var typeArguments = method.DeclaringType!.GetGenericArguments();
        var callees = new List<MethodBase>();

        var offset = 0;
        while (offset < il.Length)
        {
            var opCodeValue = (short)il[offset++];
            if (opCodeValue == 0xFE)
            {
                opCodeValue = unchecked((short)(0xFE00 | il[offset++]));
            }

            if (!OpCodesByValue.TryGetValue(opCodeValue, out var opCode))
            {
                throw new InvalidOperationException(
                    $"Unrecognised opcode 0x{opCodeValue:X4} at offset {offset - 1} of {method.Name}.");
            }

            switch (opCode.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    offset += 1;
                    break;
                case OperandType.InlineVar:
                    offset += 2;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    offset += 8;
                    break;
                case OperandType.InlineSwitch:
                    var caseCount = BitConverter.ToInt32(il, offset);
                    offset += 4 + (caseCount * 4);
                    break;
                case OperandType.InlineMethod:
                    // Only InlineMethod carries a method token. calli takes a standalone
                    // signature (InlineSig) and falls through to the default width below.
                    var token = BitConverter.ToInt32(il, offset);
                    offset += 4;
                    var callee = TryResolveMethod(module, token, typeArguments);
                    if (callee is not null)
                    {
                        callees.Add(callee);
                    }

                    break;
                default:
                    offset += 4;
                    break;
            }
        }

        return callees;
    }

    private static MethodBase? TryResolveMethod(Module module, int token, Type[] typeArguments)
    {
        try
        {
            return module.ResolveMethod(token, typeArguments, Type.EmptyTypes);
        }
        catch (ArgumentException)
        {
            // Tokens from other modules can fail to resolve; they are never the callees under test.
            return null;
        }
    }

    private static readonly Dictionary<short, OpCode> OpCodesByValue = BuildOpCodeTable();

    private static Dictionary<short, OpCode> BuildOpCodeTable()
    {
        var table = new Dictionary<short, OpCode>();
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is OpCode opCode)
            {
                table[opCode.Value] = opCode;
            }
        }

        return table;
    }
}
