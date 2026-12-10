using System.Collections.Generic;
using AssetRipper.Primitives;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Api;

namespace Cpp2IL.Core;

public class Cpp2IlRuntimeArgs
{
    //To determine easily if this struct is the default one or not.
    public bool Valid;

    //Core variables
    public UnityVersion UnityVersion;
    public string PathToAssembly = null!;
    public string PathToMetadata = null!;

    public string? WasmFrameworkJsFile;

    public List<Cpp2IlProcessingLayer> ProcessingLayersToRun = [];
    public readonly Dictionary<string, string> ProcessingLayerConfigurationOptions = new();

    public IEnumerable<Cpp2IlOutputFormat>? OutputFormats;
    public string OutputRootDirectory = null!;

    public bool LowMemoryMode;

    //dll_il_recovery tuning, applied to IlRecoveryOptions by the host application
    public int IlRecoveryMaxMethodSizeBytes = IlRecoveryOptions.MaxMethodSizeBytes;
    public int IlRecoveryMaxBlockVisitCount = IlRecoveryOptions.MaxBlockVisitCount;
    public bool IlRecoveryKeepFirstMergeState = IlRecoveryOptions.KeepFirstMergeState;
    public bool IlRecoveryRetypeLocals = IlRecoveryOptions.RetypeLocalsFromUseSites;
    public bool IlRecoveryDereferencePointerLoads = IlRecoveryOptions.DereferencePointerLoads;
    public bool IlRecoveryComputeMaxStack = IlRecoveryOptions.ComputeMaxStack;
    public bool IlRecoveryRetypeToValueTypes = IlRecoveryOptions.RetypeToValueTypes;
    public bool IlRecoveryPlaceholderConversions = IlRecoveryOptions.InsertPlaceholderConversions;
    public bool IlRecoveryTreatObjectAsPlaceholder = IlRecoveryOptions.TreatObjectAsPlaceholder;
    public bool IlRecoveryStructOwnerAddresses = IlRecoveryOptions.StructOwnerAddresses;
}
