namespace Sandbox.ShaderCompiler;

/// <summary>
/// The combo values a check compiles a module's stage with, so features that only break together are found without
/// compiling every combination: every combination when there are few (<see cref="EveryUpTo"/>), else each pair of combos
/// at each pair of their values at least once (all pairs, which also takes every value of each combo once), starting with
/// every combo at its first value. Only combinations the stage's rules allow and that have its entry point are given.
/// The editor's upgrade check and the shader corpus use it.
/// </summary>
public static class PassCombinations
{
	/// <summary>Up to this many combinations, a check compiles them all.</summary>
	public const int EveryUpTo = 8;

	/// <summary>The combinations to compile <paramref name="stage"/> of <paramref name="module"/> with (see <see cref="PassCombinations"/>).</summary>
	public static List<Dictionary<string, int>> ToCheck( PassModule module, StageKind stage, int everyUpTo = EveryUpTo )
	{
		if ( !module.Has( stage ) ) return [];
		var combos = module.Combos( stage ).Select( c => (c.Name, c.Min, Max: Math.Max( c.Min, c.Max )) ).ToList();
		bool Usable( Dictionary<string, int> values ) => module.AllowsStatic( stage, values ) && module.Allows( stage, values ) && module.Has( stage, values );
		return ToCheck( combos, Usable, everyUpTo );
	}

	/// <summary>
	/// The combinations of <paramref name="combos"/> to check: all of them up to <paramref name="everyUpTo"/>, else all pairs;
	/// each taken only when <paramref name="usable"/>.
	/// </summary>
	public static List<Dictionary<string, int>> ToCheck( IReadOnlyList<(string Name, int Min, int Max)> combos, Func<Dictionary<string, int>, bool> usable, int everyUpTo = EveryUpTo )
	{
		var first = combos.ToDictionary( c => c.Name, c => c.Min, StringComparer.Ordinal );
		var sets = new List<Dictionary<string, int>>();
		var seen = new HashSet<string>( StringComparer.Ordinal );
		void Add( Dictionary<string, int> values )
		{
			if ( seen.Add( string.Join( ',', combos.Select( c => values[c.Name] ) ) ) && usable( values ) ) sets.Add( values );
		}

		long count = 1;
		foreach ( var c in combos ) count = Math.Min( count * (c.Max - c.Min + 1), long.MaxValue / 1024 );

		if ( count <= everyUpTo )
		{
			// Every combination, the first values first
			var values = new Dictionary<string, int>( first, StringComparer.Ordinal );
			for ( var n = 0L; n < count; n++ )
			{
				Add( new Dictionary<string, int>( values, StringComparer.Ordinal ) );
				for ( int i = combos.Count - 1; i >= 0; i-- )
				{
					var (name, min, max) = combos[i];
					if ( values[name] < max )
					{
						values[name]++;
						break;
					}

					values[name] = min;
				}
			}

			return sets;
		}

		Add( first );
		if ( combos.Count == 1 )
		{
			var (name, min, max) = combos[0];
			for ( int v = min + 1; v <= max; v++ ) Add( new Dictionary<string, int>( first, StringComparer.Ordinal ) { [name] = v } );
			return sets;
		}

		// All pairs, greedily: each set made for the first pair still uncovered, its other combos chosen to cover the most
		// pairs still uncovered with the combos already chosen. A set the rules don't allow is tried again with only the
		// pair set; a pair no allowed set has is left out
		var uncovered = new HashSet<(int, int, int, int)>();
		for ( int i = 0; i < combos.Count; i++ )
		{
			for ( int j = i + 1; j < combos.Count; j++ )
			{
				for ( int a = combos[i].Min; a <= combos[i].Max; a++ )
				{
					for ( int b = combos[j].Min; b <= combos[j].Max; b++ ) uncovered.Add( (i, a, j, b) );
				}
			}
		}

		void Cover( int[] chosen )
		{
			for ( int i = 0; i < chosen.Length; i++ )
			{
				for ( int j = i + 1; j < chosen.Length; j++ ) uncovered.Remove( (i, chosen[i], j, chosen[j]) );
			}
		}

		Dictionary<string, int> Values( int[] chosen ) => Enumerable.Range( 0, combos.Count ).ToDictionary( k => combos[k].Name, k => chosen[k], StringComparer.Ordinal );

		Cover( combos.Select( c => c.Min ).ToArray() );
		while ( uncovered.Count > 0 )
		{
			var (pi, pa, pj, pb) = uncovered.First();
			var chosen = combos.Select( c => c.Min ).ToArray();
			var set = new bool[combos.Count];
			chosen[pi] = pa;
			chosen[pj] = pb;
			set[pi] = set[pj] = true;
			for ( int k = 0; k < combos.Count; k++ )
			{
				if ( set[k] ) continue;
				var best = combos[k].Min;
				var bestCovers = -1;
				for ( int v = combos[k].Min; v <= combos[k].Max; v++ )
				{
					var covers = 0;
					for ( int m = 0; m < combos.Count; m++ )
					{
						if ( !set[m] ) continue;
						if ( uncovered.Contains( m < k ? (m, chosen[m], k, v) : (k, v, m, chosen[m]) ) ) covers++;
					}

					if ( covers > bestCovers )
					{
						best = v;
						bestCovers = covers;
					}
				}

				chosen[k] = best;
				set[k] = true;
			}

			var values = Values( chosen );
			if ( !usable( values ) )
			{
				// Only the pair away from the first values
				chosen = combos.Select( c => c.Min ).ToArray();
				chosen[pi] = pa;
				chosen[pj] = pb;
				values = Values( chosen );
			}

			Add( values );
			uncovered.Remove( (pi, pa, pj, pb) );
			if ( usable( values ) ) Cover( chosen );
		}

		return sets;
	}
}
