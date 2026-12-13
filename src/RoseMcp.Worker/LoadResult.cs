using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

using RoseMcp.Contracts;

namespace RoseMcp.Worker;

/// <summary>
/// The opened workspace and the report describing how it went. The caller owns the workspace.
/// <para>
/// The properties it was opened under travel with it, so status reported later says the same thing
/// as status reported at load rather than re-deriving it from a file that may since have changed.
/// </para>
/// </summary>
/// <param name="Workspace">The workspace the design-time build opened.</param>
/// <param name="Solution">The solution as the load left it, analyzers redirected and configs and stubs added.</param>
/// <param name="Report">How the load went.</param>
/// <param name="Build">The properties the solution was loaded under.</param>
/// <param name="Inputs">What each project's evaluation imported.</param>
/// <param name="AssetsFiles">
/// Where restore writes the assets file of each project that had none in its own <c>obj/</c>, keyed by the full path
/// of its project file (<see cref="EvaluatedAssetsFiles"/>).
/// </param>
public sealed record LoadResult(
	MSBuildWorkspace Workspace,
	Solution Solution,
	WorkspaceStatusReport Report,
	BuildProperties Build,
	EvaluationInputs Inputs,
	IReadOnlyDictionary<string, string> AssetsFiles);
