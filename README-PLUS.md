# Cpp2IL-Plus — `dll_il_recovery` quality fork

Fork of [Cpp2IL](https://github.com/SamboyCoding/Cpp2IL) `development` at `e57e5d5`, branch
`il-recovery-plus`. Nothing here touches the metadata/binary loaders: every change is in the
IL-recovery output path (`MethodAnalysisContext` limits, `StackAnalyzer` limits, `IlGenerator`).

Goal: the recovered CIL should (a) decompile more methods, (b) validate as CIL, and (c) come out of
ILSpy with less type-stack noise, so the C# you read is closer to the shipped code.

## Changes

### 1. Analysis limits that dropped whole game functions
`MethodAnalysisContext.MaxMethodSizeBytes` was a hard `30000`, so any body over 30 KB was replaced by
an empty stub. Real targets have 30–90 KB bodies (UI init, localization tables, netcode receive
loops). `StackAnalyzer.MaxBlockVisitCount` was `500000`.

Both now live in `IlRecoveryOptions` (defaults 500 000 bytes / 5 000 000 blocks, `-1` disables the
cap) and are reachable from the CLI, the Core API and tests through one surface.
`MethodAnalysisContext.MaxMethodSizeBytes` and `StackAnalyzer.MaxBlockVisitCount` stayed as
forwarding properties, so existing API callers keep compiling.

Flags: `--ilr-max-method-size`, `--ilr-max-block-visit`.

### 2. `MaxStack` was written as 0
The recovery format sets `ComputeMaxStackOnBuild = false` (build-time computation throws on the
recovered stack imbalance), which left every body serialized with `.maxstack 0`. Decompilers read
that literally and validate the whole method against a zero-depth stack.

`Analysis/MaxStackFixer.cs` computes the depth after generation: it asks AsmResolver
(`CilMethodBody.ComputeMaxStack()`) and falls back to a branch-agnostic estimate
(`PopCount`/`PushCount` over `CilOpCode.StackBehaviourPop/Push`, with call sites sized from the
signature and `leave` clearing the depth) for bodies whose stack genuinely does not balance. The
estimate carries slack, so the written value stays a valid upper bound.

Flag: `--ilr-no-maxstack`.

### 3. Struct owners were loaded by value
`ldfld`/`stfld` and instance calls on a **value type** need the address of the owner. The address-of
is gone on the ISIL side, so the generator emitted a plain `ldloc`: a copy of the struct where the
validator wants a managed pointer, i.e. `Expected native int or pointer, but got VT` on every struct
field write and every struct-method call.

`IlGenerator.LoadFieldOwner` emits `ldloca` (or `ldarga` for a struct parameter) for a struct owner
at the write sites and for struct receivers in `Call`/`CallVoid`. Reference-type owners are
untouched, so reference code is bit-identical to upstream.

Flag: `--ilr-no-struct-owner`.

### 4. Locals the type analysis left untyped
When `LocalVariables` resolves nothing for a local, the generator declares it as `object`, and
IL2CPP code then stores numbers/structs into it and reads them back for arithmetic. Every such slot
boundary is a stack type mismatch: `Expected Obj, but got I4` at the store, `Unknown result type`
for the arithmetic that reads it.

`LocalRetyper.EmitStoreBridge` / `EmitLoadBridge` insert the conversions the CLR requires — `box T`
going in, `unbox.any T` coming back for value types, `castclass T` for references. They fire **only**
for locals with no resolved type (`local.Type is null`) and skip `this`, so typed code is not
rewritten. Arithmetic operands now carry the destination type as the demand, which is what lets the
loads bridge; comparisons are deliberately left undemanded because they run on references too.

Conversion targets resolve through a guarded `ImportTarget`: a type without a managed counterpart
skips the bridge instead of taking the body down (found by `Cpp2IL.Core.Tests`, which builds synthetic
`System.Int32` contexts).

Flag: `--ilr-no-placeholder-conv`.

### 5. Size-typed locals retyped from their use sites
IL2CPP keeps references in registers, so a local whose inferred type came out as `IntPtr`/`Int64`/
`Int32` is often really a reference. `LocalRetyper.Apply` retypes such a local to the type every use
site demands (call arguments, field owners, returns, constructor parameters, the returned value) and
keeps the CIL local signature in sync.

A local is skipped when it has any arithmetic, index, address-of, array or memory use
(`CollectSizeOnlyLocals`), when the demand conflicts across sites and shares no base (falls back to
`System.Object`), and for `this`. Retyping into **struct** types is off by default: a local
initialized from a constant zero turned into `DateTime x = (DateTime)0;`, which measures worse than
the int it replaced.

Flags: `--ilr-no-local-retype`, `--ilr-retype-value-types`.

### 6. Loads through a pointer-typed local
A load through a size-typed local in IL2CPP is a dereference. When the use site demands a type, the
generator now emits `ldind.ref` (reference) or `ldobj T` (struct) after the `ldloc`, next to the
existing byref handling. Flag: `--ilr-no-pointer-deref`.

### 7. Hard casts on array element types
`((SzArrayTypeAnalysisContext)array.Array.Type!).ElementType` appears in three places. A local that
never resolved to an array type made it throw `InvalidCastException`, which the output format catches
by replacing the **entire method body** with an exception-constructing stub. `GetArrayElementType`
returns the array's element type, else the element type the use site demands (a byref hint is the
address of the element), else null, and the null case emits a diagnostic plus a stack-balanced
placeholder.

## Measured effect

Target: BLOCKADE Classic (Steam), Unity `6000.6.4f1`, IL2CPP metadata v108, `GameAssembly.dll`
88 MB, 215 697 method pointers, 115 040 analyzable methods, 107 output assemblies. Decompiler:
ilspycmd 11.2.0.10050, fixed reference set, both sides of every A/B. Harness:
`tools/ab_il_recovery.sh`, full-tree metrics: `scripts/metrics.sh`.

Full tree (22 894 `.cs`), baseline `e57e5d5` → plus:

| metric | baseline | plus | Δ |
|---|---|---|---|
| ILSpy `Expected …, but got …` comments | 555 138 | 414 063 | **−25.4 %** |
| `Unknown result type` comments | 94 734 | 94 152 | −0.6 % |
| files carrying IL diagnostics | 9 152 | 9 022 | −130 |
| decompiled lines | 5 569 722 | 5 423 581 | −146 141 |
| methods over the size cap (stubbed) | 6 | 0 | −6 |
| `decompile errors` / stub bodies | 0 / 0 | 0 / 0 | — |

Recovered content, from the 6 bodies that used to be skipped:

| file | baseline | plus |
|---|---|---|
| `Assembly-CSharp/OwnParts.cs` (`OwnParts::.cctor`, 91 KB) | 476 | 7 092 |
| `Assembly-CSharp/GUIManager.cs` (`GUIManager::Init`, 34 KB) | 1 968 | 5 671 |
| `Assembly-CSharp/Lang.cs` (`Lang::Init`, 58 KB) | 4 012 | 4 269 |
| `Assembly-CSharp/Client.cs` (`Client::recv_my_data`, 50 KB) | 12 019 | 12 327 |

`.maxstack 0` bodies (measured on `Blockade.Client/ApiCore`): 32 → 0.

`NoteDecompilerIssue` calls rise ~1 % (421 890 → 425 753): the guarded array paths and placeholder
pushes now report what they did instead of silently emitting a `conv.i`.

Test suite: `Cpp2IL.Core.Tests` 86/86 pass on the fork (upstream suite, unmodified).

## Known limits, unchanged by this fork

- 3 methods still fail with `Stack state not settling` (`MainGUI::SetBlockTextureTeam`,
  `BestHTTP…DtlsReliableHandshake::SendMessage`, `BestHTTP.Examples.HubWithPreAuthorizationSample::OnConnectButton`).
  They hit 5 000 001 visited blocks with the raised cap, so the fixpoint in `StackAnalyzer.TraverseGraph`
  is non-convergent for those graphs, not merely capped. Raising the limit only buys time.
- Remaining noise after the changes, top classes: `Expected I, but got Obj`, `Expected Obj, but got
  Unknown`, `Expected VT, but got Ref`. These come from locals the type analysis typed as
  `System.Object` (a *resolved* type, so the placeholder bridge does not apply) and from
  struct-by-reference calls. Fixing them means pushing types through `MetadataResolver`, not patching
  the IL emitter.
- A `box`/`unbox.any` bridge is a reconstruction of what the slot must have held, not a fact from the
  binary. It is always paired (box in, unbox out) and only on untyped slots, and the C# reads as a
  cast, so the reader can see where it happened.
- IL recovery stays heuristic: expect `//IL_xxxx` comments, mangled state-machine names, no original
  local names (IL2CPP ships no PDB).

## Build

```bash
git clone <this repo> && cd Cpp2IL-Plus
dotnet build Cpp2IL/Cpp2IL.csproj -c Release -f net10.0
dotnet test Cpp2IL.Core.Tests/Cpp2IL.Core.Tests.csproj -c Release -f net10.0
```

All defaults are on; `--help` lists the `ilr-*` flags. To attribute a regression to one pass, disable
it and re-run the A/B harness.
