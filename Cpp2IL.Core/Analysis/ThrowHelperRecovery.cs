using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Finds exception throw helper functions. These eventually look up the type they throw by name
/// (via <c>Class::FromName(corlib, "System", "NullReferenceException")</c>), so the type name appears
/// as a plain C string in the helper's body.
/// </summary>
public static class ThrowHelperRecovery
{
    private const int MaxDepth = 5;
    private const int MaxRaiserDepth = 3;
    private const int MaxStringLength = 64;

    public static TypeAnalysisContext? GetThrownException(ApplicationAnalysisContext appContext, ulong address)
    {
        var name = ResolveName(appContext, address, MaxDepth, new Search());

        if (name == null)
            return null;

        var type = appContext.LibCpp2IlContext.ReflectionCache.GetType(name);

        return type == null ? null : appContext.ResolveContextForType(type);
    }

    // Whether the provided method raises whatever exception it is handed
    // e.g. il2cpp_codegen_raise_exception, il2cpp_codegen_rethrow_exception, vm::Exception::Raise
    public static bool IsExceptionRaiser(ApplicationAnalysisContext appContext, ulong address)
    {
        if (address == 0)
            return false;

        if (appContext.ExceptionRaisersByAddress.TryGetValue(address, out var cached))
            return cached;

        var keyFunctions = appContext.GetOrCreateKeyFunctionAddresses();
        var raise = keyFunctions.il2cpp_vm_exception_raise;

        if (raise == 0)
            return false;

        // grab the c++ exception raise method from the end of il2cpp::vm::Exception::Raise
        var nativeThrow = appContext.InstructionSet.InspectPotentialThrowHelper(appContext, raise).CallTargets.LastOrDefault();

        // and then check if we're calling it, or Raise itself, whichever the wrapper does
        var wanted = new HashSet<ulong> { keyFunctions.ResolveTrampoline(raise), raise };

        if (nativeThrow != 0)
            wanted.Add(nativeThrow);

        var result = nativeThrow != 0 && ReachesCall(appContext, address, wanted, 0, []);

        appContext.ExceptionRaisersByAddress[address] = result;
        return result;
    }

    // A raiser raises whatever it is handed every time it is called, so only the way in that nothing can skip is followed:
    // a function that raises when some test fails is not one
    private static bool ReachesCall(ApplicationAnalysisContext appContext, ulong address, HashSet<ulong> wanted, int depth, HashSet<ulong> visited)
    {
        if (wanted.Contains(address))
            return true;

        if (depth >= MaxRaiserDepth || !visited.Add(address))
            return false;

        var (_, callTargets) = appContext.InstructionSet.InspectUnconditionalPath(appContext, address);

        return callTargets.Any(target => ReachesCall(appContext, target, wanted, depth + 1, visited));
    }

    // One lookup of the name of an exception, which has to know when the functions it came back to were still being looked at
    private sealed class Search
    {
        public readonly HashSet<ulong> OnPath = [];
        public int CutShort;
    }

    // The name of the exception that the function at the address builds or raises whatever it is handed, found in what it does
    // before its first branch and in what it calls there, down to the given number of functions. Finding a name is final; not
    // finding one only says that nothing is within that many functions of it, so a function looked at with less depth to spare
    // by one lookup is looked at again by another that reaches it with more.
    private static string? ResolveName(ApplicationAnalysisContext appContext, ulong address, int remaining, Search search)
    {
        if (address == 0)
            return null;

        if (appContext.ThrowHelperNamesByAddress.TryGetValue(address, out var known) && known != null)
            return known;

        if (remaining <= 0)
            return null;

        if (appContext.ThrowHelperSearchDepthByAddress.TryGetValue(address, out var searched) && searched >= remaining)
            return null;

        // a function that is already being looked at is not looked at again from inside itself
        if (!search.OnPath.Add(address))
        {
            search.CutShort++;
            return null;
        }

        var cutBefore = search.CutShort;
        var (dataReferences, callTargets) = appContext.InstructionSet.InspectUnconditionalPath(appContext, address);

        var name = FindExceptionName(appContext, dataReferences);

        if (name == null)
        {
            foreach (var target in callTargets)
            {
                name = ResolveName(appContext, target, remaining - 1, search);

                if (name != null)
                    break;
            }
        }

        search.OnPath.Remove(address);

        if (name != null)
            appContext.ThrowHelperNamesByAddress[address] = name;
        else if (search.CutShort == cutBefore)
            appContext.ThrowHelperSearchDepthByAddress.AddOrUpdate(address, remaining, (_, current) => Math.Max(current, remaining));

        return name;
    }

    private static string? FindExceptionName(ApplicationAnalysisContext appContext, IReadOnlyList<ulong> dataReferences)
    {
        foreach (var address in dataReferences)
            if (ReadCStringAtVirtualAddress(appContext, address) is { } text && text.EndsWith("Exception", StringComparison.Ordinal))
                return text;

        return null;
    }

    //TODO didn't we have a helper for this somewhere? Can't find it. Maybe got deleted. Maybe it's just too late
    internal static string? ReadCStringAtVirtualAddress(ApplicationAnalysisContext appContext, ulong address, int maxLength = MaxStringLength)
    {
        long offset;

        try
        {
            offset = appContext.Binary.MapVirtualAddressToRaw(address, false);
        }
        catch
        {
            return null;
        }

        if (offset <= 0)
            return null;

        var content = appContext.Binary.GetRawBinaryContent();
        var end = offset;

        while (end < content.Length && end - offset < maxLength && content[(int)end] != 0)
        {
            var c = content[(int)end];

            if (c < 32 || c >= 127)
                return null;

            end++;
        }

        if (end == offset || end >= content.Length || content[(int)end] != 0)
            return null;

        var characters = new char[end - offset];

        for (var i = 0; i < characters.Length; i++)
            characters[i] = (char)content[(int)offset + i];

        return new string(characters);
    }
}
