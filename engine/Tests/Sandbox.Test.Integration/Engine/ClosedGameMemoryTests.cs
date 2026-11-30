namespace EngineTests;

/// <summary>
/// What a load's end does with the managed heap (<see cref="Sandbox.ClosedGameMemory.CompactAfterLoad"/>).
/// </summary>
[TestClass]
public class ClosedGameMemoryTests
{
	/// <summary>
	/// A game's load doesn't end with a compaction behind its loading screen: that stopped every thread for a second of
	/// Construct's load to give memory back. The editor's still compacts.
	/// </summary>
	[TestMethod]
	public void OnlyTheEditorCompactsAfterALoad()
	{
		Assert.IsFalse( Sandbox.ClosedGameMemory.CompactsAfterLoad( editor: false ), "a game's load doesn't compact" );
		Assert.IsTrue( Sandbox.ClosedGameMemory.CompactsAfterLoad( editor: true ), "the editor's does" );
	}
}
