using System.Collections.Concurrent;

namespace Sandbox.ShaderCompiler;

public sealed partial class PassModule
{
	readonly ConcurrentDictionary<StageKind, Lazy<(PassModule Module, IReadOnlyList<string> Runtime)?>> generic = new();

	/// <summary>
	/// A stage's generic form (<see cref="GenericCombos"/>): a module of the same path whose text reads the dynamic combos it
	/// declares at run time where it can, and those combos. Compiled with the stage's other values, without those combos,
	/// one compile serves every value of them. Null when none can be read at run time. Made once per stage.
	/// </summary>
	public (PassModule Module, IReadOnlyList<string> Runtime)? Generic( StageKind stage ) => generic.GetOrAdd( stage, s => new( () => MakeGeneric( s ) ) ).Value;

	(PassModule Module, IReadOnlyList<string> Runtime)? MakeGeneric( StageKind stage )
	{
		if ( !Has( stage ) ) return null;
		var candidates = Combos( stage ).Where( c => !c.Static && c.Name != GpuDrivenCombo && System.Text.RegularExpressions.Regex.IsMatch( Text, $@"\bDynamicCombo\s*\(\s*{c.Name}\b" ) ).Select( c => c.Name ).ToList();
		if ( candidates.Count == 0 ) return null;
		if ( GenericCombos.Transform( Text, candidates, IncludesNow().Select( i => i.Text ) ) is not { } form ) return null;
		return (new PassModule( Path, form.Text, searchPaths ) { SurfaceLayout = SurfaceLayout }, form.Runtime);
	}
}
