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

using PyMCU.Common;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;

namespace PyMCU.Pipeline.Phases;

/// <summary>
/// The whole-program scans that read the tree as the frontend left it, then the AST-to-AST
/// transforms (async, namedtuple), run before IR generation lowers anything. The scans ride
/// along because they read syntax the transforms erase and fill generator state keyed by the
/// pre-transform nodes.
/// </summary>
public class AstTransformPhase : CompilerPhaseBase
{
    // Still reported as "IR Generation": a transform error used to surface from that phase, and
    // its name is what the driver prints after [BUILD_FAIL] and shows as the progress label.
    public override string Name => "IR Generation";

    protected override bool Guard(CompilationContext context)
    {
        if (context.RootAst != null) return true;
        context.HasErrors = true;
        return false;
    }

    protected override void Run(CompilationContext context)
    {
        DataTypeExtensions.SetPointerWidth(context.DeviceConfig.PointerWidth);

        // Read before the transforms below erase the syntax they scan.
        context.ProgramFacts = ProgramFacts.ScanSyntax(context.RootAst!, context.NamedModules.Values);

        var irGen = new IRGenerator();
        irGen.PrepareProgram(context.RootAst!, context.NamedModules, context.DeviceConfig,
            context.SourceLines, context.ModuleSourceLines, context.ProjectModules,
            context.ModulePaths, context.ProgramFacts);
        context.IrGenerator = irGen;
    }
}
