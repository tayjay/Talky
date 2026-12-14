using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using LabApi.Features.Console;
using Mirror;
using PlayerRoles;
using PlayerRoles.FirstPersonControl;
using PlayerRoles.FirstPersonControl.NetworkMessages;
using RelativePositioning;

namespace Talky.Handlers;

internal static class LookSyncPatches
{
    // Reuse the deployed ID so an upgrade can remove stale Talky callbacks.
    private const string OwnerId = "ca.taytay.talky.cedmod-sync";
    private const BindingFlags StaticDeclared = BindingFlags.Static | BindingFlags.DeclaredOnly |
                                                BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Harmony Patcher = new Harmony(OwnerId);
    private static readonly MethodInfo TranspilerMethod =
        typeof(LookSyncPatches).GetMethod(nameof(Transpiler), StaticDeclared);
    private static MethodInfo _target;
    private static PatchTargetKind _targetKind;
    private static int _callbackFailureLogged;

    private enum PatchTargetKind
    {
        None = 0,
        Stock = 1,
        CedMod = 2,
    }

    private const string CedModPatchTypeName =
        "CedMod.Addons.Sentinal.Patches.FpcServerPositionDistributorPatch";
    private const string HelperName = "GetNewSyncData";

    private static readonly Type[] StockTargetParameterTypes =
    {
        typeof(ReferenceHub),
        typeof(ReferenceHub),
        typeof(FirstPersonMovementModule),
        typeof(bool),
    };

    private static readonly Type[] CedModTargetParameterTypes =
    {
        typeof(ReferenceHub),
        typeof(ReferenceHub),
        typeof(FirstPersonMovementModule),
        typeof(bool),
        typeof(bool),
    };

    private static readonly Type[] WriteAllParameterTypes =
    {
        typeof(ReferenceHub),
        typeof(NetworkWriter),
    };

    private static readonly MethodInfo MouseLookGetter =
        typeof(FirstPersonMovementModule).GetProperty(
                nameof(FirstPersonMovementModule.MouseLook),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetGetMethod(true);

    private static readonly ConstructorInfo FpcSyncDataConstructor =
        typeof(FpcSyncData).GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[]
            {
                typeof(FpcSyncData),
                typeof(PlayerMovementState),
                typeof(bool),
                typeof(RelativePosition),
                typeof(FpcMouseLook),
            },
            null);

    private static readonly MethodInfo SelectorMethod =
        typeof(LookSyncPatches).GetMethod(
            nameof(SelectSerializedMouseLook),
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

    internal static bool HasOwnedPatchState() =>
        _target != null || Harmony.HasAnyPatches(OwnerId);

    internal static void RemovePatches()
    {
        // Scope removal to our owner, including callbacks left by a previous assembly.
        foreach (MethodBase original in Harmony.GetAllPatchedMethods().ToArray())
        {
            if (Harmony.GetPatchInfo(original)?.Owners.Contains(OwnerId) == true)
                Patcher.Unpatch(original, HarmonyPatchType.All, OwnerId);
        }

        if (Harmony.HasAnyPatches(OwnerId))
            throw new InvalidOperationException("Harmony still reports Talky-owned look-sync patches.");

        _target = null;
        _targetKind = PatchTargetKind.None;
    }

    internal static bool ApplyStockPatches(out string detail)
    {
        MethodInfo target = typeof(FpcServerPositionDistributor).GetMethod(
            HelperName, StaticDeclared, null, StockTargetParameterTypes, null);
        return ApplyTarget(PatchTargetKind.Stock, target, out detail);
    }

    internal static bool ApplyCedModPatches(Assembly cedModAssembly, out string detail)
    {
        Type patchType = cedModAssembly?.GetType(CedModPatchTypeName, false, false);
        if (patchType == null)
        {
            detail = "CedMod's Sentinal patch type was not found";
            return false;
        }

        MethodInfo prefix = patchType.GetMethod("Prefix", StaticDeclared, null, WriteAllParameterTypes, null);
        MethodInfo writeAll = typeof(FpcServerPositionDistributor).GetMethod(
            nameof(FpcServerPositionDistributor.WriteAll), StaticDeclared, null, WriteAllParameterTypes, null);
        if (prefix?.ReturnType != typeof(bool) || writeAll?.ReturnType != typeof(void) ||
            Harmony.GetPatchInfo(writeAll)?.Prefixes.Any(patch => Equals(patch.PatchMethod, prefix)) != true)
        {
            detail = "CedMod's exact Sentinal WriteAll prefix is not installed";
            return false;
        }

        MethodInfo target = patchType.GetMethod(HelperName, StaticDeclared, null, CedModTargetParameterTypes, null);
        return ApplyTarget(PatchTargetKind.CedMod, target, out detail);
    }

    private static bool ApplyTarget(PatchTargetKind kind, MethodInfo target, out string detail)
    {
        if (!TryValidateTarget(kind, target, out detail))
            return false;

        if (_targetKind == kind && Equals(_target, target) && VerifyPatch(target))
            return true;

        try
        {
            RemovePatches();
            _target = target;
            _targetKind = kind;
            Patcher.Patch(target, transpiler: new HarmonyMethod(TranspilerMethod) { priority = Priority.Last });
            if (!VerifyPatch(target))
                throw new InvalidOperationException("Harmony did not register Talky's transpiler.");

            Interlocked.Exchange(ref _callbackFailureLogged, 0);
            return true;
        }
        catch (Exception exception)
        {
            Exception cause = exception.GetBaseException();
            detail = $"{kind} look-sync patch failed. {cause.GetType().Name}: {cause.Message}";
            // Do not hide a failed rollback. The plugin retains ownership until cleanup succeeds.
            RemovePatches();
            return false;
        }
    }

    private static bool VerifyPatch(MethodInfo target) =>
        Harmony.GetPatchInfo(target)?.Transpilers.Count(patch =>
            patch.owner == OwnerId && Equals(patch.PatchMethod, TranspilerMethod)) == 1;

    private static bool TryValidateTarget(PatchTargetKind kind, MethodInfo target, out string detail)
    {
        Type[] expected = kind == PatchTargetKind.Stock ? StockTargetParameterTypes : CedModTargetParameterTypes;
        if (target == null || !target.IsStatic || target.ContainsGenericParameters ||
            target.ReturnType != typeof(FpcSyncData) ||
            !target.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(expected))
        {
            detail = $"{kind} GetNewSyncData signature is incompatible";
            return false;
        }

        if (SelectorMethod == null || MouseLookGetter == null || FpcSyncDataConstructor == null)
        {
            detail = "The expected game look-sync members could not be resolved";
            return false;
        }

        MethodBody body = target.GetMethodBody();
        if (body == null || body.ExceptionHandlingClauses.Count != 0)
        {
            detail = $"{kind} helper has a missing or unsupported exception-handling body";
            return false;
        }

        detail = $"{kind} {target.Name}";
        return true;
    }

    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        if (original == null || !Equals(original, _target) || _targetKind == PatchTargetKind.None)
            throw new InvalidOperationException("Talky's transpiler target state is unavailable.");

        // Build a separate list and return it only after every insertion point has been checked.
        bool cedMod = _targetKind == PatchTargetKind.CedMod;
        int expected = cedMod ? 2 : 1;
        int anchors = 0;
        List<CodeInstruction> rewritten = new List<CodeInstruction>();
        CodeInstruction previous = null;
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.blocks.Count != 0)
                throw new InvalidOperationException("Unexpected look-sync exception region.");

            if (previous != null && previous.Calls(MouseLookGetter) &&
                (instruction.opcode == OpCodes.Newobj || instruction.opcode == OpCodes.Call) &&
                Equals(instruction.operand, FpcSyncDataConstructor))
            {
                if (instruction.labels.Count != 0)
                    throw new InvalidOperationException("A look-sync constructor is also a branch target.");

                // The live look is already on the stack. Select its presentation proxy before construction.
                rewritten.Add(new CodeInstruction(OpCodes.Ldarg_0));
                rewritten.Add(new CodeInstruction(OpCodes.Ldarg_1));
                rewritten.Add(new CodeInstruction(OpCodes.Ldarg_2));
                rewritten.Add(new CodeInstruction(OpCodes.Ldarg_3));
                rewritten.Add(cedMod
                    ? new CodeInstruction(OpCodes.Ldarg_S, (byte)4)
                    : new CodeInstruction(OpCodes.Ldc_I4_0));
                rewritten.Add(new CodeInstruction(OpCodes.Call, SelectorMethod));
                anchors++;
            }

            rewritten.Add(instruction);
            previous = instruction;
        }

        if (anchors != expected)
            throw new InvalidOperationException($"Expected {expected} look-sync constructor anchors, found {anchors}.");

        return rewritten;
    }

    internal static FpcMouseLook SelectSerializedMouseLook(
        FpcMouseLook liveMouseLook,
        ReferenceHub receiver,
        ReferenceHub target,
        FirstPersonMovementModule movement,
        bool isInvisible,
        bool nearPositioning)
    {
        if (liveMouseLook == null)
            return null;

        try
        {
            FakeLookHandler handler = Plugin.Instance?.FakeLookHandler;
            FpcMouseLook selected = handler?.SelectSerializedMouseLook(
                liveMouseLook,
                receiver,
                target,
                movement,
                isInvisible,
                nearPositioning);
            return selected ?? liveMouseLook;
        }
        catch (Exception exception)
        {
            LogCallbackFailure(exception);
            return liveMouseLook;
        }
    }

    private static void LogCallbackFailure(Exception exception)
    {
        if (Interlocked.Exchange(ref _callbackFailureLogged, 1) != 0)
            return;

        try
        {
            Logger.Error(
                "Talky's look-sync selector failed; the live look will be serialized unchanged: " +
                exception);
        }
        catch
        {
            // Diagnostic logging must not disrupt position synchronization.
        }
    }
}
