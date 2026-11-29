using Sandbox.ShaderCompiler;

namespace BorealisGpuTests;

/// <summary>
/// The combinations a check compiles a module's stage with (<see cref="PassCombinations"/>): all of a few; else every pair of
/// combos at every pair of values, so two features that only break together are compiled together; never one the rules forbid.
/// </summary>
[TestClass]
public class PassCombinationsTests
{
	static readonly Func<Dictionary<string, int>, bool> Any = _ => true;

	[TestMethod]
	public void FewCombinationsAreAllChecked()
	{
		var sets = PassCombinations.ToCheck( [("S_A", 0, 1), ("S_B", 0, 1)], Any );
		Assert.AreEqual( 4, sets.Count );
		Assert.IsTrue( sets[0].Values.All( v => v == 0 ), "the first values first" );
		Assert.IsTrue( sets.Any( s => s["S_A"] == 1 && s["S_B"] == 1 ), "both together" );
	}

	[TestMethod]
	public void ManyCombinationsCoverEveryPair()
	{
		var combos = new List<(string Name, int Min, int Max)> { ("S_A", 0, 1), ("S_B", 0, 1), ("S_C", 0, 2), ("S_D", 0, 1), ("S_E", 0, 1), ("D_F", 0, 1) };
		var sets = PassCombinations.ToCheck( combos, Any );
		Assert.IsTrue( sets[0].Values.All( v => v == 0 ), "the first values first" );
		Assert.IsTrue( sets.Count < 96, $"{sets.Count}: fewer than every combination" );
		for ( int i = 0; i < combos.Count; i++ )
		{
			for ( int j = i + 1; j < combos.Count; j++ )
			{
				for ( int a = combos[i].Min; a <= combos[i].Max; a++ )
				{
					for ( int b = combos[j].Min; b <= combos[j].Max; b++ )
					{
						var (x, y) = (combos[i].Name, combos[j].Name);
						Assert.IsTrue( sets.Any( s => s[x] == a && s[y] == b ), $"{x}={a} with {y}={b}" );
					}
				}
			}
		}
	}

	[TestMethod]
	public void CombinationsTheRulesForbidAreLeftOut()
	{
		var combos = new List<(string Name, int Min, int Max)> { ("S_A", 0, 1), ("S_B", 0, 1), ("S_C", 0, 1), ("S_D", 0, 1) };
		var sets = PassCombinations.ToCheck( combos, v => !(v["S_A"] == 1 && v["S_B"] == 1) );
		Assert.IsFalse( sets.Any( s => s["S_A"] == 1 && s["S_B"] == 1 ) );
		Assert.IsTrue( sets.Any( s => s["S_A"] == 1 && s["S_C"] == 1 ) && sets.Any( s => s["S_B"] == 1 && s["S_D"] == 1 ), "the other pairs are still checked" );
	}
}
