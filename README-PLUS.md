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

### 8. Member access through a struct pointer was thrown away
il2cpp passes structs as pointers, and the lifter keeps the member access as `[pointer + offset]`. The
generator only handled a zero offset, so every non-zero offset fell into
`NoteDecompilerIssue("Unmanaged memory load: …")` and the value became a literal `0` — **259 818** such
losses in the BLOCKADE corpus (struct fields, `BitWriter` protocol code, protocol packet readers).

`ResolveFieldPath` walks the owner's instance fields (base chain included) and matches the offset; if the
offset lands inside a value-type field it recurses, so `[b+8]` becomes the path `Impact.X`. Generic
instance owners go through the existing `GenericInstanceFieldLayout`. Loads emit the `ldfld` chain,
stores `ldflda` for the intermediate members and `stfld` on the last, and `[structPtr + 0]` read as a
single value resolves to the struct's first field when the demanded type matches it exactly (a plain
dereference of the struct stays a dereference).

Stores through a pointer previously vanished silently into a `pop`; they now say so
(`Unmanaged memory store`), which is why the diagnostic count goes up while real code replaces `X = 0f;`.

```
// baseline                                                    // plus
Jet = (int)b;   // +4 "Unmanaged memory load"                 Jet = (int)b;
X = 0f; Y = 0f; Z = 0f; Ticks = 0;                            X = (float)b.Impact;
                                                              Y = b.Impact.Y;
                                                              Z = b.Impact.Z;
                                                              Ticks = (int)b.Ticks;
```

### 9. The stack-size fixpoint did not terminate
`TraverseGraph` overwrote a merge block's incoming stack size whenever a predecessor disagreed, then
walked on and re-propagated it. On any loop through that merge the two values ping-pong, so the walk
never settles: `MainGUI::SetBlockTextureTeam` and two BestHTTP methods died with `Stack state not
settling` at 500 000 blocks, at 5 000 000 blocks, at any cap.

The walk now keeps the first incoming value at a disagreeing merge, records the block, and reports
`Stack size conflict at N merge block(s); the first incoming value was kept, the output could be wrong!`
(25 sites in this corpus). Termination follows from each block's incoming state being written once, and
the visit cap stays as the safety net it was meant to be. Upstream behaviour is available with
`--ilr-repropagate-merge-state` for A/B.

### 10. `System.Object` slots as placeholders — measured neutral, off by default
Widening the bridge set of §4 to locals the analysis resolved to exactly `System.Object` moved the
subset metric from 25 200 to 25 205 type-mismatch comments, i.e. nothing, and re-measured after §12 it
is 26 007 → 26 012, slightly negative. A bridge into a slot the analysis resolved on purpose is a
fabricated cast, so it stays behind `--ilr-object-placeholder`, off.

§12 is a different thing: it bridges slots that are *untyped* (`local.Type is null`), which the
generator declares as placeholders.

### 11. Generic struct layouts were computed like reference types
`GenericInstanceFieldLayout` started the instance layout at `2 * pointerSize`, which is the object header
(klass + monitor) of a *reference* type. Structs are laid out inline with no header, and the field types
of the generic types that matter here are structs: `ReadOnlySpan<T>._pointer` is `ByReference<T>`, which
is a generic instance with no definition of its own, so `type.Fields` was empty and the whole layout was
abandoned. Result: `span.Length` never resolved, and every `[spanPtr+8]` stayed an
`Unmanaged memory load` placeholder.

- header size: 0 for value types, `2 * pointerSize` for reference types
- a generic instance is laid out from its generic type
- `GetSizeAndAlignment` computes user-struct sizes recursively (depth-limited) instead of bailing
- the generator resolves offsets for open generic definitions, not only instantiated ones, and the
  first-field rule of §8 uses the computed layout

In the BLOCKADE corpus this is the single largest content change of the round: Span/ReadOnlySpan-shaped
placeholders 8 805 → 944 (−89 %), total `Unmanaged memory load` 232 418 → 222 226.

```
// baseline                                                        // plus
Cpp2ILHelpers.NoteDecompilerIssue(                                ReadOnlySpan<Part> b = (ReadOnlySpan<Part>)
  "Unmanaged memory load: [a @ rcx (…ReadOnlySpan`1<Part>)+8]");     Unsafe.AsPointer(ref Unsafe.AddByteOffset(ref obj2, 64));
bool flag2 = (nint)obj2 >= 0;                                     …
```

### 12. The bridges have to be paired, and integral demands are legal
§4 shipped with a load bridge that rejected integral demands (`IsIlLocalType` excludes the size-typed
types). Arithmetic on a placeholder slot demands exactly that, so `state - 1` on a placeholder stayed
untyped: ILSpy answered `Unknown result type` for the operation and `Expected Obj, but got Unknown` for
everything consuming it.

Two changes:
- the load bridge takes any type `unbox.any` / `castclass` can target, integers included;
- the store bridge for arithmetic results uses the *arithmetic* type, not the operand slot's type, so
  the value flowing back into a placeholder slot is boxed on the way in.

That is the largest single noise reduction of the fork: full-tree `Expected …` comments 417 752 →
318 384, `Unknown result type` 94 307 → 21 485 (−77 %), and on the A/B subset `Expected Obj, but got I4`
6 950 → 315.

The asymmetry was only visible as a delta: the first cut removed the `Unknown` family while adding 6 330
`Expected Obj, but got I4`, and that is what pointed at the unboxed value returning to a slot unboxed.

### 13. An unresolved memory access should say what it touches
`Unmanaged memory load: [x @ rdx (Il2CppClass<System.Object[]>)+40]` reads as unmanaged data. It is not:
il2cpp reads its own class / method metadata through the same pointer + offset shape, and static fields
are read through an absolute address. Reporting-only change - the diagnostic now names the case:

```
il2cpp runtime metadata load: Il2CppClass<System.Object[]> +0x40
Static field storage load at 0x184B5AC18 (not resolved to a field)
```

Full tree: the "unmanaged" bucket 222 247 -> 123 281, with 89 556 and 14 778 sites moved into the two
named buckets. The total diagnostic count is unchanged - this is about what a reader learns from it.

### 14. Untyped locals cannot be retyped at the generator (negative result)
The largest remaining memory group is accesses through locals with no type at all (72 486 sites). The
obvious move - let `LocalRetyper.Apply` type a local whose `Type` is null, using the same use-site
evidence it already uses for size-typed locals - was implemented and measured: **0 diagnostics changed**.
Those locals never appear as plain operands in typed positions; they appear only as memory bases, where
the retyper has no demand to read. Typing them needs the analysis layer (see Known limits). Removed.

### 15. Frame-relative accesses: the frame pointer is not in the ISIL (negative result)
The largest remaining bucket after §13 is `[vN @ rbp_v1+100]` (18 819 sites). Both available
hypotheses were measured and both are dead:

1. *The alias scan is too narrow.* `ResolveFrameAliases` looks for `mov rX, rsp` only in
   `graph.EntryBlock.Successors`. Counted over the corpus: `rbp` is a memory base in **5 197** methods,
   `mov rbp, rsp` exists in **715** — and `entry == anywhere` for all 715, so it is never established
   later in the graph either. Widening the scan cannot reach the other 4 482.
2. *The local carries the frame slot* (`mov v4, &stack_-38` as an alias source): 0 occurrences across
   5 296 methods (§14). What survives is `Register "rbp"` with no assigning instruction, i.e. the frame
   layout those offsets are relative to was never recorded.

Nothing was changed. Recovering the 715 that do establish `rbp = rsp` would also need liveness tracking
across the graph, since any other write to `rbp` drops the alias.

### 16. What reporting frame stores costs the reader
Upstream silently popped stores to frame slots; this fork reports them (§13). Checked at method level,
`WeaponsController.FireGP`: the plus output keeps every line of the baseline's logic
(`if (_net != null && _net.HasLauncher(weapon.WeaponID) && _gp != 0)` … `_net.Fire(…)`, `_gp - 1`,
`_sound.PlaySound_GPLauncher()`) and adds seven notes at the top for `[v1 @ rsp+8]` … `[rsp-58]`. The
baseline's shorter version of that method exists *because* those stores were dropped, so the two
outputs are not equivalent — the baseline is the lossy one.

### 17. A constant-address operand is image data, not a static field
§13 labelled every `[0x…]`-shaped access "Static field storage … (not resolved to a field)". That was
wrong, and the check is cheap: parse the PE headers and see where those addresses live.

`GameAssembly.dll` has `ImageBase 0x180000000`, `SizeOfImage 0x578D000` (91.8 MB). All 4 972 distinct
addresses (14 778 sites) fall inside it: `.rdata` (read-only constants) and `.data` (initialised
globals). A static field block is allocated by the runtime *outside* the image, so a constant address
known at build time cannot be one.

So the label now reads the image and says what is there, via `MapVirtualAddressToRaw` +
`GetByteAtRawAddress`, decoding as float/double when the access asks for one:

```
Image data load at 0x184283BD8 (image float 0.5)
Image data load at 0x184283C60 (image float NaN)
Image data load at 0x184B5AC18 (image bytes 0x84DB4328)
```

The wording keeps the claim inside what is known: in `.data` those bytes are the image's *pre-run*
content, not necessarily the value the code reads at runtime, so it says "image bytes", not "value".

Formatting is pinned to `CultureInfo.InvariantCulture` — the first run printed `0,01` and `не число`
under the Russian locale, which would have made the output differ by machine language.

Full tree: 10 577 loads + 4 200 stores relabelled, 619 float / 8 double / 14 150 raw-bytes labels,
1 site outside the image, and **0** "static field storage" labels left. The mismatch metrics are
unchanged (318 360 / 21 485), which is the check that this was labelling and not code generation.

### 18. Where the untyped memory bases come from (census, negative result)
§14 closed the generator-side idea. The analysis-side one was measured instead of assumed: a census at
the end of the type-propagation fixpoint counts every local that stays untyped while being used as a
memory base, and asks where its type should have come from (114 000 methods sampled):

| | sites |
|---|---|
| untyped bases (unique locals) | 98 961 |
| parameters / `this` | **0** — already typed |
| defined by another memory operand (chain members) | 69 467 (70 %) |
| copied from an untyped local | 13 954 |
| phi / other | 9 521 |
| defined by a call | 5 342 |
| copied from a typed local | 653 |
| never defined | 28 |

So there are roughly 15 500 *roots* and about 83 000 chain members hanging off them. The call rule is
not the problem: of 5 342 call-defined bases only **10** are resolved calls whose result stayed untyped.
The other 5 333 are unresolved targets — 4 166 of them an immediate address, 4 149 of those inside
GameAssembly, and only **17** resolvable to a PE export (`il2cpp_class_get_static_field_data`). The rest
are 1 167 non-immediate targets and 9 521 phi-rooted chains with no typed input.

The 653 "copied from a typed local" are not a gap either: the census sees only the last write to a
local, and `PropagateMove` already types local→local copies.

What this says: the missing type comes from calls into the image's native code, for which the shipped
artifact carries no symbol, and from phi chains seeded by nothing. Pointer chains over native buffers are
exactly what `Unmanaged memory load` should describe — so the label is right and the information needed
to type those bases is not in the file. Nothing was changed.

### 19. Static field access, resolved on evidence instead of a hardcoded offset
A static field read is two steps: load the class's static block (`[class + staticFieldsOffset]`), then
the field through it. Cpp2IL seeds the block pointer only at the offset it hardcodes for 64-bit, 0xB8.
In this corpus that seed fires **zero** times over 115 040 methods: 0xB8 appears 6 times in the output,
while a typed class pointer is read at 0x98 **37 973** times. The static block is somewhere else in this
il2cpp build, so every static field access fell through to an unresolved placeholder.

Guessing an offset would be the wrong fix - if 0x98 were, say, `typeDefinition`, the block pointer would
be typed wrong and field names would come out wrong. So the pointer is typed only when there is evidence:

- the method must use that pointer at offsets that are **all** static fields of that same class. One
  matching offset proves nothing, because an instance pointer is read at small offsets too;
- offsets already known to be metadata reads (0x40, 0x50, 0x5C, 0xB0, 0xB8, 0xC0, 0xE0, 0x12A, 0x132,
  0x133, 0x138) are excluded, so a metadata read is never mistaken for a block.

Measured with a probe (removed): 42 000 candidate accesses, **41 574 resolved (99 %)**, 426 unresolved on
base-type and generic-inheritance chains. The loose variant that accepted a single match was measured and
rejected: 7 657 candidates stayed unresolved at offsets 0x4 and 0x8, i.e. instance pointers mislabelled
as static blocks.

The content that comes back is ordinary game code:

```
// baseline: LocalMatch declares 'private static readonly float HoleFor;' and never reads it
// plus
if (HoleFor > num9) { … }
float num5 = num4 - HoleFor;
```

Full tree: `Unmanaged memory load` 123 281 → 89 889, `Il2CppClass` metadata reads 89 556 → 45 719,
`Expected …` comments 318 360 → 239 112, decompiled lines 5 308 535 → 5 071 001. In `LocalMatch.cs` alone
the unmanaged placeholders go 810 → 410.

### 20. "Method not found" is native code, and trampolines are only a quarter of it
The largest remaining diagnostic is `Method not found @0x…`: 115 766 sites over 1 582 distinct
addresses, every one of them inside the image's `.text`. Two sub-shapes, measured by reading the bytes at
each address:

| shape | sites |
|---|---|
| a direct jump (`E9`/`EB`) into the image — a trampoline | 29 241 (25 %) |
| the start of a function body (prologue bytes) | 86 525 (75 %) |

Trampolines were worth fixing, and in the right place: the x86 lifter marks a call unmanaged when the
target is not in `MethodsByAddress`, so a trampoline's own address loses the managed calling convention.
Following the jump chain *at lift time* keeps that convention, where patching the target later in
`MetadataResolver` could not — the arguments would stay unmanaged. Implemented in
`X86InstructionSet.ResolveThunkTarget` (E9 rel32 / EB rel8, up to 4 hops).

Effect: 115 766 → 115 309 sites, i.e. **457**. Small, because the chains do not end in managed methods:
`0x1802F2A80` (15 782 sites) jumps to `0x18033E850`, which is also not a method entry. Neither address is
a PE export — the image's export table holds a single function — so these are native helpers with no
symbol in the shipped file, and there is nothing to name them with.

Kept anyway: it is correct, it costs nothing, and it is the only part of this bucket that is resolvable.

### 21. The unimplemented-instruction family: scalar doubles and numeric conversions
`Not implemented instruction` was 9 701 sites over 1 199 distinct instructions, and the x86 lifter simply
had no case for most of them. Two families were implementable with what ISIL already expresses:

- **scalar double arithmetic** — `addsd`, `subsd`, `mulsd`, `divsd` (and the VEX forms) now reuse the
  `*ss` cases, with the constant-reader told to read 8 bytes instead of 4;
- **float comparisons** — `comisd`, `ucomisd` join `comiss`/`ucomiss`.

Conversions needed a new ISIL op, because no existing one carries a destination type:
`OpCode.Convert` takes the source as operand 1 and the destination type as operand 2, and the generator
picks `conv.r8` / `conv.r4` / `conv.i4` / `conv.i8` / `conv.u4` from it. Mapped: `cvtsi2sd`, `cvtsi2ss`,
`cvtss2sd`, `cvtsd2ss` (float/double), `cvttss2si`, `cvtss2si` (int32), `cvttsd2si`, `cvtsd2si` (int64).

`cvttsd2si` had been sitting in a group that renders it as a plain move, which drops the truncation; it
moved to the converting path.

Result: `Not implemented instruction` 9 701 → **4 205** (−57 %), and the code shows the arithmetic that
was missing:

```
double num3 = (double)obj4 + (double)obj5;
float num = (float)(double)(int)matchClock.SimHz__BackingField;
```

What is left in that family is not implementable faithfully: `addps`/`mulps`/`subps` (1 505 sites) are
packed 4-lane operations and ISIL has no vector type, so mapping them to a scalar op would invent
semantics; `sqrtsd`/`sqrtss` (355) and `psrldq` (225) have no ISIL op either.

### 22. Lost jump targets leave the method (negative result)
`Invalid instruction: … Jump target not found in method` was 4 000 notes. The lift decodes the method's
bytes linearly, so a target missing from that list means the branch leaves the method. Measured where the
targets actually go (probe, removed): of ~6 500 misses, **6 499 are outside the method's bytes** —
5 963 far past the end, 536 within 64 bytes of it, 0 before the start, and exactly **1** inside the method
but not at a decoded boundary. So this is not a truncated-range or decoder-desync bug.

Only **329** of those targets are managed method entries, so a tail-call fix would recover 5 % of them;
the rest is native code, the same wall as §20.

### 23. The vtable offset was 8 bytes off, and that was all the virtual calls needed
`Indirect call: … (should have been resolved before IL gen)` was 31 831 sites. The resolver for
vtable dispatch already existed (`ResolveVirtualCalls`), and it already computed the slot from
`[klass + addend]` — but with a hardcoded vtable offset of 0x138 and 16-byte `VirtualInvokeData` pairs.

The offsets say otherwise. Of 19 344 class-typed indirect calls with a numeric addend, **19 342** sit
`8 mod 16` away from 0x138, and only 2 are multiples of 16 — so those offsets are `0 mod 16` away from
**0x140**. The build's vtable starts 8 bytes later than the constant assumes (the code already carried a
`TODO this is almost certainly not correct on every version`).

Both offsets are now tried, the hardcoded one first, so a build that matches the original constant
behaves exactly as before. `scripts/vtable_spacing.py` prints the distribution and is the check to rerun
on another target.

Full tree: indirect calls 31 831 → **13 155** (18 676 resolved to a real method), `Expected …` comments
238 284 → 227 592, notes 382 466 → 363 390, decompiled lines 5 069 703 → 5 018 096. `Unknown result type`
moved the other way, 21 169 → 21 273 (+104): a resolved call brings the callee's real signature into
scope, which surfaces mismatches that were previously hidden behind a placeholder.

What does not resolve: the 5 158 `[vN @ reg]` calls with no class type at all, open generic parameters
(`<accountIds>j__TPar>`), and slots past the type's vtable count.

### 24. Two more dead ends, measured rather than assumed

**`sqrt` cannot be emitted.** `sqrtsd`/`sqrtss` (355 sites) were implemented end to end — a new
`OpCode.Sqrt`, its destination/source switches, the lifter cases — and then hit the wall at emission:
AsmResolver 6.0.0-rc.1 has no `Sqrt` opcode at all. The string heap of `AsmResolver.PE.dll` contains
`Conv_R8`, `Neg`, `Div_Un` and no `Sqrt`/`SquareRoot`/`Sqr`, and there is no `OpCodeKind`/`Unary` to build
one by hand. Reverted; the alternatives (a `System.Math.Sqrt` member reference, or a hand-built opcode)
would add an external dependency to the generated assemblies for 355 sites.

**Frame slots are not convertible safely.** The ~28 000 `[vN @ rsp±K]` / `[vN @ rbp_vN±K]` accesses look
like the biggest remaining family, and the tempting fix — map each offset to a synthetic local — is wrong
in two ways that no metric would reveal:

- positive offsets (`[rsp+8]`, `[rsp+10]`, 2 454 stores) are the *caller's* frame: argument slots a later
  `call` reads from the stack. Putting them in a local changes what the callee sees;
- `rsp` moves inside a method, so the same `(rsp, K)` pair denotes different slots at different points. A
  per-method offset→local map would merge distinct slots and silently read the wrong value.

A conversion that is wrong does not show up as a metric — it shows up as wrong code — so it is not worth
doing without a frame model, which is the same missing piece as §15.

### 25. Calling a method that has no analysed body: name it, do not invent it
`Method not found @0x…` was 115 268 sites. A probe at the emission point asked whether the address is a
known method pointer in the metadata even though no analysed method sits there: of 100 000 sampled sites,
**43 345 (43 %)** are.

Two attempts to *resolve* those calls were measured and both failed:

- post-hoc in `MetadataResolver`, resolving the definition behind the pointer: **+12 260** `Expected …`
  comments and three methods turned into exception bodies. The reason is structural — the lifter built
  this call against the unmanaged convention, which lays out every argument register, so the operand count
  never matches any signature. (The first version of that pass also crashed: `FirstOrDefault()` is an
  extension method and the lookup is nullable, so an address that is not a pointer threw
  `ArgumentNullException` inside generation.)
- at lift time, via `ResolveContextForMethod(definition)`: **−2 notes**. Those definitions have no analysis
  context at all, so the fallback is a no-op. Dropped.

What was kept is the honest half: when the address is a known method pointer, say what is called.

```
Call to Vector3i..ctor() at 0x1806051E0 (no analysed body at this pointer)
```

`Method not found` 115 268 → 65 888, and 49 376 sites now name their callee, with the declaring type's
full name — without it three separate `BitWriter` types (Protocol, P20…P24) are indistinguishable:

```
Call to Blockade.Protocol.BitWriter.Fail at 0x1815DE5D0 (no analysed body at this pointer)
Call to System.Math.Abs at 0x… (no analysed body at this pointer)
```

The names also say what the bucket is, and it is not only the engine: 20 252 of them are the game's own
`Blockade.Protocol.*`, 5 701 `System.Math`, 2 153 `UnityEngine.UIElements`, 1 852 `System.String`,
1 419 `System.Runtime`, 1 412 `System.Environment`, 1 010 `BestHTTP.SecureProtocol`, 550
`Epic.OnlineServices`. There is no `Blockade.Protocol` assembly in the output at all — only
`Blockade.Net2`, which carries that namespace, and `Blockade.Protocol.Frozen` (P20…P24) — so those
calls target a type whose image is not emitted. The corlib and engine groups are the straightforward
case: their implementation ships outside `GameAssembly`. Either way `ResolveContextForMethod` returns null
because the declaring type's image is not loaded, not because the method is missing.

The remainder (65 888) are addresses that are not method pointers at all — native code, §20.

One measurement from this work was a false signal worth recording: an intermediate run reported notes
363 390 → 97 877 and decompiled lines 5 018 096 → 3 066 750. That was not improvement — the crashing pass
had replaced method bodies with exception text, so there was less code left to describe. It was caught by
reading one method's body, not by the metrics.

### 26. Those callees are analysed — the pointer is just not the recorded one
§25 explained the named calls as "the declaring type's image is not loaded". A probe said otherwise, and
the probe is the number to keep: of 45 000 named-call sites sampled, the declaring type resolved in
**45 000 / 45 000**, and the method definition was present in that type's `Methods` in **45 000 / 45 000**.
The callee *is* analysed and decompiled.

So the miss is in the key, not in the data: `MethodsByAddress` is populated from
`InstructionSet.GetPointerForMethod(m)`, while the metadata map `MethodsByPtr` is built from
`Il2CppMethodDefinition.MethodPointer`. For these calls the two disagree, so an address lookup against the
first fails while the second finds the definition.

Resolving the target anyway was measured twice and stays rejected (§25): the call was lifted against the
unmanaged convention, which lays out every argument register, so the operand count never matches the
signature — emitting it produced +12 260 `Expected …` comments and three methods turned into exception
bodies. Binding arguments to a signature we did not observe would be inventing them.

What the label carries instead is the declared signature and the fact that the callee exists:

```
Call to System.BitConverter.ToInt64(System.Byte[] value, System.Int32 startIndex) at 0x182DEE570
  (analysed method; this pointer is not the one the analysis recorded)
```

49 376 labels. A reader can now find the callee in the output and see its real parameters.

### 27. Shared bodies: the resolver skips them, and that was 14 673 calls
§26 said the callee is analysed and the pointer merely differs. The reason the operand stayed an
Immediate is one line in the main call resolver:

```csharp
// Duplicated/Shared method bodies are resolved later in ResolveCallsViaMethodInfo/ResolveAmbiguousCalls.
if (targetMethods is not [{ } singleTargetMethod])
    continue;
```

An address with more than one candidate is left to later passes that are, by their own comment,
"conservative by design" — and they do not cover the remainder.

Two censuses located it. In the lifter's unmanaged branch: 460 000 calls, **0** of them with a target the
metadata knows as a method pointer — so the unresolved calls did not come from there. In the generator:
of 100 000 Immediate-target call sites, **49 151** are in `MethodsByAddress`, i.e. the lifter did take the
managed branch and something later never converted the operand.

Committing a shared body is only safe when the candidates are indistinguishable end to end, because the
lifter builds the operand layout for one of them. Three variants were measured on the full tree:

| rule | notes | `Expected …` |
|---|---|---|
| staticness + parameter count + return type | −36 390 | **+10 436** |
| … also same declaring type | −949 | +943 |
| **full signature** (staticness, parameter types in order, return type) | **−15 099** | **+806** |

The loose rule's +10 436 comments are not noise: comparing parameter *counts* while ignoring their types
lets a layout built for one candidate be emitted against another, so those comments are evidence of
mis-binding. The shipped rule compares parameter types element by element
(`MetadataResolver.SameSignature`), which keeps 41 % of the loose rule's gain at 8 % of its noise.

Named labels went 49 376 → 34 703: 14 673 of them are now real calls.

### 28. What a typed base that still misses actually is
The `Unmanaged memory …` notes with a *typed* base look like resolver failures — 23 934 of them, e.g.
`[v412 @ rdx_v2 (System.Int32)+B0]`, `[v138 @ rcx_v5 (UnityEngine.Vector3[])+28]`. A census of the
resolver's misses gives the top owner types:

| owner | misses |
|---|---|
| `Il2CppMethodInfo` | 29 222 |
| `System.Byte[]` | 20 445 |
| `System.Object[]` | 19 622 |
| `System.String[]` | 16 898 |
| `System.UInt32[]` | 15 866 |
| `Il2CppClass<…>` | 15 096 |

Two of those rows are runtime metadata (§13) and four are arrays. For the arrays the question is whether
the offsets are element accesses: an il2cpp SZArray header is 32 bytes, so an offset ≥ 32 whose distance
to 32 is a multiple of the element size would be `array[i]`.

`scripts/array_base_shapes.py` answers it on the output: **30** array-typed constant-offset accesses
reach the C# at all, **27** of them sit inside the 32-byte header (top offset `0x10`), and **0** are
aligned element accesses. There is no element-access population to convert — the offsets are header and
other reads, so turning them into `array[i]` would invent indices.

The same applies to the indexed shape, `[v186 @ rcx_v11+20+buffer @ rdx (System.Byte[])]`: the base is a
bare register with no type, so there is nothing for the field or element lookup to resolve against.

### 29. Lowering packed SIMD: checked before writing it, and it does not fit
The proposal was to lower `punpcklbw`/`punpcklwd` (and then the packed float arithmetic) onto primitives
ILIL already has, rather than declaring the family unrepresentable. Feasibility was checked first, and it
fails on three counts:

1. **ISIL has no lane primitive.** `ISIL/OpCode.cs` contains no extract/insert/concat/shuffle, and no
   bit-vector type. A bit-slice lowering would need one, and an aggregate lowering needs somewhere to put
   the register's bytes.
2. **The generator cannot load a bare register.** `LoadOperand`'s switch covers Immediate, FloatLiteral,
   DoubleLiteral, StringLiteral, LocalVariable, ArrayLength, AddressOf, ArrayAccess, FieldReference,
   MemoryOperand and the runtime metadata types — there is no `case Register`. A register is a whole-value
   operand used for call targets and argument slots, not storage a byte can be read from.
3. **CIL has no 128-bit slot either**, which is the same wall that blocked `sqrt` (§24: AsmResolver has no
   `Sqrt` opcode at all).

So the aggregate approach is not a bounded patch: it needs new ISIL primitives, register loading in the
emitter, and a 128-bit CIL representation. Recorded as a redesign; not attempted.

What ships instead is the part that is honest and cheap: the note says what the instruction computes, so a
reader reconstructing a protocol parser by hand has the lane layout rather than a mnemonic.

```
Not implemented instruction: "punpcklbw xmm1,xmm0: interleaves the low 8 bytes of both operands
  into the low 64 bits (a0,b0,a1,b1,...,a7,b7), zeroing the high half"
Not implemented instruction: "mulps xmm0,xmm2: multiplies the four 32-bit float lanes element-wise"
```

The count is unchanged — `Not implemented instruction` stays at 4 205, covering mulps 534, addps 534,
subps 437, psrldq 225 and the two punpck forms (18 between them). This is labelling, not removal, and the
metrics did not move (228 389 / 21 927), which is the check that it was labelling.

## Measured effect

Target: BLOCKADE Classic (Steam), Unity `6000.6.4f1`, IL2CPP metadata v108, `GameAssembly.dll`
88 MB, 215 697 method pointers, 115 040 analyzable methods, 107 output assemblies. Decompiler:
ilspycmd 11.2.0.10050, fixed reference set, both sides of every A/B. Harness:
`tools/ab_il_recovery.sh`, full-tree metrics: `scripts/metrics.sh`.

Full tree (22 894 `.cs`), baseline `e57e5d5` → plus (this branch):

| metric | baseline | plus | Δ |
|---|---|---|---|
| methods decompiled | 115 037 / 115 040 | **115 040 / 115 040** | 100 %, no stubs |
| ILSpy `Expected …, but got …` comments | 555 138 | **228 376** | **−58.9 %** |
| `Unknown result type` comments | 94 734 | **21 927** | **−76.9 %** |
| files carrying IL diagnostics | 9 152 | 8 743 | −409 |
| decompiled lines | 5 569 722 | 5 010 357 | −559 365 |
| methods over the size cap (stubbed) | 6 | 0 | −6 |
| `Stack state not settling` | 3 | **0** | −3 |
| `Unmanaged memory load` placeholders | 259 818 | 89 841 | **−169 977** |
| static field accesses resolved by name | 0 | **41 574** | see §19 |
| calls named with their signature | 0 | **34 703** | was 49 376; 14 673 became real calls, see §25–§27 |
| shared-body calls resolved to a method | 0 | **14 673** | see §27 |
| `Not implemented instruction` | — | **4 205** | was 9 701, see §21 |
| indirect (virtual) calls resolved to a method | 0 | **18 676** | 31 831 → 13 155 left, see §23 |
| `Method not found` (not a method pointer: native code) | — | 65 888 | was 115 268, see §20, §25 |
| `NoteDecompilerIssue` calls | 421 890 | 348 264 | −73 626 |
| `decompile errors` / stub bodies | 0 / 0 | 0 / 0 | — |

On the fixed A/B subset (1 105 files) the same comparison: 35 634 → 19 914 `Expected …` comments (−44.1 %).

Recovered content, from the bodies that used to be skipped:

| file | baseline | plus |
|---|---|---|
| `Assembly-CSharp/OwnParts.cs` (`OwnParts::.cctor`, 91 KB) | 476 | 7 092 |
| `Assembly-CSharp/GUIManager.cs` (`GUIManager::Init`, 34 KB) | 1 968 | 5 671 |
| `Assembly-CSharp/Lang.cs` (`Lang::Init`, 58 KB) | 4 012 | 4 269 |
| `Assembly-CSharp/Client.cs` (`Client::recv_my_data`, 50 KB) | 12 019 | 12 327 |
| `Assembly-CSharp/MainGUI.cs` (`SetBlockTextureTeam`, stack fixpoint) | `throw new Exception("Decompilation failed: …")` | real method body |

`.maxstack 0` bodies (measured on `Blockade.Client/ApiCore`): 32 → 0.

`NoteDecompilerIssue` calls rise (421 890 → 466 788) because §7/§8 report what used to be silent: an
array type that never resolved, a store through a pointer that is still dropped, a frame slot with no
type. Fewer hidden losses, more visible ones.

Test suite: `Cpp2IL.Core.Tests` 86/86 pass on the fork (upstream suite, unmodified).

## Known limits and residual noise

- No method in this corpus is dropped any more: **115 040 / 115 040**. Where the graph is genuinely
  ambiguous (25 merge sites here), the body carries `Stack size conflict …` or
  `Method ends with non empty stack …` instead of becoming a stub.
- The 123 281 remaining "unmanaged" accesses are not field accesses. The largest group is a base local
  with no type (72 486); typing those needs the analysis layer — retyping them in the generator measures
  as exactly 0 (§14), and a census of where those bases should get their type from says the roots are
  unresolved calls into native code with no symbols in the file, plus phi chains (§18). Frame slots
  relative to `rbp` (18 819) need a frame layout ISIL does not record
  (extending `ResolveFrameAliases` to local bases registered 0 aliases across 5 296 methods, so that
  code was dropped; and only 715 of the 5 197 methods that use `rbp` as a base ever contain
  `mov rbp, rsp`, all of them at the entry block — see §15). The runtime-metadata (89 556) and
  image-data (14 777) reads are named per §13 and §17; the image-data ones are constants and
  pre-run global storage in the image, and what the runtime holds there is not knowable from the file.
- Remaining ILSpy noise after the changes, top classes on the A/B subset: `Expected I, but got Obj`
  (4 363), `Expected VT, but got Ref` (3 061), `Expected Obj, but got I` (2 459). The middle one is
  visible in `AirBomb.Write`: the receiver is a raw pointer computed by `AddByteOffset`, IL2CPP calls
  the struct method on it, and valid CIL cannot call an instance method on a native int — rendering
  `((Pos*)ptr)->Write(ref w)` is the honest answer, and forcing a struct copy there would make the
  callee mutate a copy. The others come from locals the type analysis resolved to `System.Object`
  (see §10) and need type propagation in `MetadataResolver`, not patches to the IL emitter.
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
