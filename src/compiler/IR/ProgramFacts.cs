/*
 * -----------------------------------------------------------------------------
 * PyMCU Compiler (pymcuc)
 * Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
 *
 * SPDX-License-Identifier: MIT
 *
 * -----------------------------------------------------------------------------
 * SAFETY WARNING / HIGH RISK ACTIVITIES:
 * THE SOFTWARE IS NOT DESIGNED, MANUFACTURED, OR INTENDED FOR USE IN HAZARDOUS
 * ENVIRONMENTS REQUIRING FAIL-SAFE PERFORMANCE, SUCH AS IN THE OPERATION OF
 * NUCLEAR FACILITIES, AIRCRAFT NAVIGATION OR COMMUNICATION SYSTEMS, AIR
 * TRAFFIC CONTROL, DIRECT LIFE SUPPORT MACHINES, OR WEAPONS SYSTEMS.
 * -----------------------------------------------------------------------------
 */

using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

/// <summary>
/// What the whole-program scans learned about the tree before any function is lowered. The
/// lowering only reads these answers; nothing it does adds to them, which is why they are
/// held behind read-only members and not as fields of the generator next to the tables the
/// lowering does mutate. Computed in two stages because one scan reads syntax the async and
/// namedtuple transforms erase and another reads the tree they leave.
/// </summary>
public sealed record ProgramFacts
{
    /// Whether ANY handler in the program binds a name with `as`. One input to the generator's
    /// programRecordsRaiseMessages -- the store itself is gated on that.
    public bool BindsExceptionObject { get; init; }

    /// Whether a handler that binds `as e` catches everything (a bare `except`, `Exception`,
    /// `BaseException`). A runtime-raised exception records the text CPython gives it only
    /// when something can read it: this, <see cref="BoundHandlerTypes"/>, or the
    /// unhandled-exception report.
    public bool BoundHandlersCatchAll { get; init; }

    /// The exception types a handler that binds `as e` can catch.
    public IReadOnlySet<string> BoundHandlerTypes { get; init; } = new HashSet<string>();

    /// The scans that read the tree as the parser and the frontend left it, before the
    /// AST-to-AST transforms run.
    public static ProgramFacts ScanSyntax(ProgramNode main, IEnumerable<ProgramNode> imported)
    {
        var modules = imported.ToList();
        var (catchAll, types) = IRGenerator.BoundHandlerTypes(main, modules);
        return new ProgramFacts
        {
            BindsExceptionObject = IRGenerator.ProgramBindsExceptionObject(main, modules),
            BoundHandlersCatchAll = catchAll,
            BoundHandlerTypes = types,
        };
    }
}
