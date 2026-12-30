# 🦅 Cvolo Programming Language

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![ANTLR](https://img.shields.io/badge/Parser-ANTLR_4-red?logo=antlr)](https://www.antlr.org/)
[![LLVM](https://img.shields.io/badge/Backend-LLVM-6A1B9A?logo=llvm)](https://llvm.org/)
[![Documentation](https://img.shields.io/badge/Documentation-Online-007ACC?logo=readthedocs)](https://cvololang.github.io/book/)

📖 **Official documentation:** [Read Cvolo Docs](https://cvololang.github.io/book/)

**Cvolo** is a compiled systems programming language designed to combine the performance and memory safety of languages like C/Rust with the familiar, clean syntax of C#.

Writing low-level code or performance-critical systems often forces developers to choose between the syntax ergonomics of high-level languages (like C# or Java) and the raw power of GC-free execution (like C++ or Rust). Cvolo bridges this gap. By implementing compile-time ownership tracking instead of a heavy runtime Garbage Collector, Cvolo provides deterministic memory management without sacrificing developer productivity.

> [!NOTE]
> The name "Cvolo" is a combination of the letter **C** (representing its ancestry and C#-style syntax) and **Volo** (Latin for "to fly" or "to wish"), representing speed, freedom from runtime overhead, and intent.

## ✨ Key Features

- 🛠️ **C#-Like Syntax:** Clean, structured, and highly intuitive for developers coming from the .NET ecosystem.
- 🚫 **No Garbage Collector:** Low-level memory control with zero runtime pause times.
- 🛡️ **Compile-Time Memory Safety:** An ownership and borrowing model enforced by the compiler to prevent data races, use-after-free, and double-free bugs. Moves, lifetimes, initialization, cleanup, and `NoAlias` boundaries are verified before code generation.
- 🔄 **Explicit Mutability Control:** Clear distinction between immutable values (`val`) and mutable variables (`var`).
- 🔗 **Explicit Borrowing:** Controlled referencing using `ref Type` (read-only borrow) and `refvar Type` (writable borrow) patterns, with receivers declared explicitly as `ref this` or `refvar this`.
- ⚡ **Native Compilation:** Powered by LLVM, compiling verified programs directly to optimized native binaries. Ordinary structs use automatic padding-aware layout, with `[SequentialLayout]` available when an explicit sequential representation is required.
- 🧩 **Zero-Allocation String Interpolation:** Interpolations lower directly into the compiler-owned `Formatter` sink through `IFormattable`/`IStringable` contracts, preserving evaluation order without materializing intermediate strings.
- 🏗️ **Struct Extension Blocks:** Out-of-line method definitions, constructors, interface/protocol conformances, and generic contracts separating data layout from behavior.
- 🎯 **Options, Results, and Defaults:** Nullable-style options (`T?`), pattern matching (`is Some`), coalescing (`??`), optional chaining (`?.`), explicit `Result<T, E>` contracts with checked error handling, and default function/constructor parameters.
- 🔤 **Unicode Strings and Unified Memory:** Immutable UTF-8 `string` with borrowed views, a 32-bit Unicode scalar `char` distinct from 8-bit native `nchar`, and compiler-managed `heap` owners backed by the `Allocator` contract (`Heap<T, A>`, `HeapArray<T, A>`). String and heap lifetimes are cleaned up deterministically at scope exit.

---

## 📝 Syntax Preview

| Category | Cvolo Syntax | Description | Ownership Semantics |
| :--- | :--- | :--- | :--- |
| **Immutable Variable** | `val x = 5;` <br> `val int x = 5;` | Declares an immutable variable (value cannot be reassigned). | The variable owns the resource. Safe default. |
| **Mutable Variable** | `var y = 10;` <br> `var int y = 10;` | Declares a mutable variable. | The owner can modify the value. |
| **Ownership Transfer (Move)** | `val s2 = s1;` | Transfers ownership of a resource from `s1` to `s2`. | `s1` becomes invalid (unusable and inaccessible). |
| **Immutable Reference** | `ref Point r = ref point;` | Borrows a value as read-only (equivalent to `&T` in Rust). | Allows reading the data without transferring ownership. |
| **Mutable Reference** | `refvar Point r = refvar value;` | Borrows a value with write access (equivalent to `&mut T` in Rust). | Allows modifying the data. Only one active mutable reference allowed. |
| **Array Replication** | `var int[100] numbers(42);` | Initializes a static array of 100 elements filled with `42`. | Stack-allocated and initialized by the compiler. |
| **Struct Initialization** | `Point p = Point { X: 10, Y: 20 };` | Initializes a struct with named fields; contextual `default(T)` produces a valid zero state when `T` is defaultable. | Value owned inline unless placed behind `heap`. |
| **String Interpolation** | `Console.WriteLine($"X: {p.X}");` | Zero-allocation, compile-time lowered formatting through the `Formatter` sink. | Evaluates interpolated expressions in order and writes them directly to the sink. |
| **Extension Blocks** | `extension Point : IFormattable { void Format(refvar Formatter f) { ... } }` | Attaches behavior, constructors, and contract conformances to an existing type out-of-line. | Receiver mutability is explicit through `ref this` / `refvar this` when required. |
| **Options & Coalescing** | `int? p = 42;` <br> `if (p is Some v) { ... }` <br> `val n = p ?? 0;` | Represents optional values with pattern matching and short-circuiting coalescing. | `Some` is an active union payload; `None` is the absent state. |
| **Entry Point** | `int main() { ... }` | The main entry point of the program. | Starts program execution. |

Here is a quick look at how Cvolo combines C#-like aesthetics with native memory safety concepts:

```csharp
using System;

struct Point
{
    int X;
    int Y;
}

extension Point : IFormattable
{
    void Move(refvar this, int dx, int dy)
    {
        X = X + dx;
        Y = Y + dy;
    }

    void Format(refvar Formatter formatter)
    {
        formatter.Write($"Point({X}, {Y})");
    }
}

int main()
{
    // Immutable variable
    val limit = 100;

    // Initialize a struct with named fields
    var Point myPoint = Point { X: 10, Y: 20 };

    // Mutate through an extension method
    myPoint.Move(5, 5);

    // Formatting lowers directly to the Formatter sink
    Console.WriteLine(myPoint);

    // Heap-owned object, released automatically on scope exit
    var Point p2 = heap Point { X: 100, Y: 200 };
    Console.WriteLine($"Heap point: X = {p2.X}, Y = {p2.Y}");

    // Dynamic heap array, released automatically on scope exit
    var int[] buffer = heap int[limit];
    buffer[0] = 42;

    return 0;
}
```

---

## 🛠 Compiler Architecture ("The Sandwich")

The Cvolo compiler is structured as a pipeline. Established tools handle parsing and native code generation, while the semantic core — canonical types, queries, ownership, and lowering — is implemented in C# and produces a verified module before any machine code is emitted.

```
 [Source Code .cvl]
         │
         ▼
 ┌──────────────────────────┐
 │ ANTLR Frontend (Syntax)  │ ──► Parses source into the syntax tree
 └──────────────────────────┘
         │
         ▼
 ┌──────────────────────────┐
 │ Semantic Core (C#)       │ ──► Canonical TypeId identity & type facts
 │                          │ ──► Dependency-tracked semantic queries
 │                          │ ──► Typed constants & generic specialization
 │                          │ ──► Canonical bound HIR
 └──────────────────────────┘
         │
         ▼
 ┌──────────────────────────┐
 │ Verified Lowering (C#)   │ ──► Typed CFG MIR with places & effects
 │                          │ ──► Ownership, cleanup & structure verifiers
 └──────────────────────────┘
         │
         ▼
 ┌──────────────────────────┐
 │  VerifiedModule (opaque) │ ──► Only this capability enters the backend
 └──────────────────────────┘
         │
         ▼
 ┌──────────────────────────┐
 │ LLVM Backend (LLVMSharp) │ ──► LLVM IR, optimization & native codegen
 │ + clang linker driver    │ ──► Links the final native binary (.exe / ELF / Mach-O)
 └──────────────────────────┘
         │
         ▼
 [ Native Binary ]
```

1. **Frontend (ANTLR):** Converts `.cvl` source text into a syntax tree using the Cvolo grammar. The frontend is purely syntactic; it does not decide types, overloads, or ownership.
2. **Semantic Core (C#):** Builds the canonical `TypeUniverse`/`TypeId` identity, authoritative type facts, target layouts, and ABI plans. A dependency-aware query engine tracks declarations, signatures, constants, specializations, and bodies across compilation revisions. Const expressions are evaluated by a typed constant engine, generics carry per-specialization constraint evidence, and every executable operation — including generated and specialized bodies — is bound into canonical HIR. The same semantic snapshot feeds package resolution and editor tooling.
3. **Verified Lowering (C#):** Lowers HIR into a typed control-flow MIR with explicit places, operands, effects, and cleanup obligations. Structural and semantic verifiers check types, ownership, move/modification paths, borrow liveness, definite initialization, and resource cleanup before finalizing an opaque `VerifiedModule`.
4. **Backend (LLVM via LLVMSharp):** Accepts only a `VerifiedModule`, translates it to LLVM IR, and lets LLVM optimize and emit target-specific machine code. A native clang driver links the result; `--debug`/`-g` adds DWARF or CodeView debug information. Extensions can also be inspected through HIR, MIR, and CFG dumps (`--emit-hir`, `--emit-mir`, `--emit-cfg`).

The standard-library boundary is explicit: `libraries/Base` is always available and contains the core contracts (`Option`, `Result`, `IFormattable`, `Formatter`, `Allocator`, memory/layout types, and compiler attributes), while `System` is import-driven (`Console`, `System.Math`, and related modules) and exists in a compilation only when requested.

---

## 🚀 Quick Start (Compiler Setup)

> [!WARNING]
> 🚧 **WIP Notice:** The compiler is under active development. The current release line is **0.0.21-alpha**; use the test suite in `src/Cvolo.Tests` as the behavioral reference for supported language features.

### Prerequisites
* [.NET 11 SDK](https://dotnet.microsoft.com/download)
* LLVM / Clang 20 or newer (Cvolo emits LLVM 20.1.2 IR; required for linking and native output)

### Installing LLVM / Clang 20 on Linux

Cvolo emits LLVM 20.1.2 IR and invokes an external `clang` executable to compile and link native output. Debian/Ubuntu's default clang may be older (for example clang 19) and fail on LLVM 20 IR with `error: expected icmp predicate`. Install LLVM/Clang 20 or newer and confirm `clang --version` reports 20 or newer.

Cvolo searches for `clang` in this order: the compiler directory, its `tooling/` directory (and `tooling/<rid>/`), `~/.cvolo/tooling` (and its `<rid>/` subdirectory), `PATH`, then standard LLVM install locations.

#### Debian / Ubuntu

```bash
sudo apt-get update
sudo apt-get install -y wget
wget https://apt.llvm.org/llvm.sh
chmod +x llvm.sh
sudo ./llvm.sh 20
sudo apt-get install -y clang-20 lld-20
sudo update-alternatives --install /usr/bin/clang clang /usr/bin/clang-20 100
sudo update-alternatives --install /usr/bin/ld.lld ld.lld /usr/bin/ld.lld-20 100
clang --version
```

If `clang --version` still reports an older version, add the directory containing `clang-20` to `PATH` or symlink it as `clang` next to the Cvolo executable. Alternatively, unpack an official LLVM 20 or newer Linux release and place its `clang` executable in the compiler directory or `tooling/` with the matching linker available to clang.

### Building the Compiler
1. Clone the repository:
   ```bash
   git clone https://github.com/IgorShaposhnikov/Cvolo.git
   cd Cvolo
   ```
2. Build the project:
   ```bash
   dotnet build src/Cvolo.slnx
   ```
3. Run the compiler while developing:
   ```bash
   dotnet run --project src/Cvolo -- check path/to/program.cvl
   dotnet run --project src/Cvolo -- build path/to/program.cvl
   dotnet run --project src/Cvolo -- run path/to/program.cvl
   ```

The CLI exposes `build`, `run`, `check`, `clean`, `new`, `restore`, `pack`, and `pkg`. Use `--debug`/`-g` for debug information, `-O0`…`-O3` (or `Os`/`Oz`) for optimization, and `--emit-hir`, `--emit-mir`, `--emit-cfg`, or `--emit-ir` to inspect compiler output.

---

## 🗺 Roadmap

**Current release:** `v0.0.21-alpha` completes the unified semantic pipeline, verified lowering, generic contracts, options/results, default parameters, safe unions, formatting contracts, unified memory/allocators, and Unicode strings.

### 0.0.22 — Compile-Time Composition & Data Contracts (Design Package)

> [!NOTE]
> The 0.0.22 specification package is currently under design review and is **not frozen or implemented**. It targets declarative compile-time type composition, data contracts, generic specialization, reflection, and type guarantees.

- [ ] **Generic interfaces & generic extension method constraints** — verify and finish generic interface contracts; constraints scoped to individual generic extension methods.
- [ ] **Variadic generics** — explicit compile-time type packs (`..N`), pack declarations/aliases, and pack expansion in parameters and fields.
- [ ] **Structural data protocols** — `struct protocol` requires accessible stored fields; ordinary protocols may require fields and methods; generic protocols with bound returns.
- [ ] **Advanced embed composition** — flat `embed` for structs, unions, and enums with canonical origin merging and `base<T>` origin qualification.
- [ ] **Visibility, protected access, `[RequireConstructor]`, structural type conversion, and bodyless type declarations** — finalize access authority, construction-only guarantees, strict fresh-value projection, and declaration shorthand.
- [ ] **Explicit contract result unions** — explicit named result unions built from scalar generic unions; no inferred unions.
- [ ] **Compile-time reflection core** — static descriptors for names, fields, attributes, and layout; preserve `typeof(T)`, `sizeof<T>`, `alignof<T>`, `offsetof<T>`.
- [ ] **Runtime reflection (optional)** — opt-in runtime metadata with explicit cost; runtime values cannot create static types.
- [ ] **Reflection pack transformations & compile-time evaluation** — descriptor queries/filters producing packs (`Where`/`ToPack`), static iteration over packs with `..` expansion, and generated DTO-style types.
- [ ] **Type expansion view** — read-only tooling/LSP view of effective members, provenance, and target layout.
- [ ] **Extensible storage & ownership contracts** — opt-in contracts for storage, ownership, liveness, provenance, and effects without hidden allocations, bitmaps, GC, or global registries.

**Prerequisite fix:** resolve the union initializer payload regression for contextual `:` and `=` initializers before starting 0.0.22 implementation. Shared `refvar` is planned for the 0.0.23 line, not 0.0.22.

---

## 🤝 Contributing

Contributions to Cvolo are welcome! If you are interested in compiler design, ANTLR grammars, or working with LLVM, feel free to check out our open issues or submit a pull request.

Before making changes to the parser, semantic pipeline, or language behavior, review the relevant increment specifications in `CvoloIncs/` and the test suite under `src/Cvolo.Tests/` — the tests and increment documents are the source of truth for supported syntax and semantics.
