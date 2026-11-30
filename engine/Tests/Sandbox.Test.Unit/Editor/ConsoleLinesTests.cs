using Editor;

namespace EditorTests;

/// <summary>
/// The console output's lines (<see cref="ConsoleLines"/>): a repeat of the last line only counts until the line is written
/// again, and each output keeps its own lines, so clearing one or opening a second never leaves another rewriting a line
/// that isn't there.
/// </summary>
[TestClass]
public class ConsoleLinesTests
{
	static LogEvent Line( string message ) => new() { Message = message, Logger = "test", Level = LogLevel.Info };

	[TestMethod]
	public void RepeatsCountUntilTheLineIsWrittenAgain()
	{
		var lines = new ConsoleLines( 10 );
		lines.Add( Line( "a" ) );
		Assert.IsFalse( lines.RepeatPending );

		Assert.IsTrue( lines.Repeat( Line( "a" ) ) );
		Assert.IsTrue( lines.Repeat( Line( "a" ) ) );
		Assert.IsTrue( lines.RepeatPending );
		Assert.AreEqual( 1, lines.Count );
		Assert.AreEqual( 2, lines[0].Repeats );

		Assert.IsFalse( lines.Repeat( Line( "b" ) ), "a different line isn't a repeat" );

		Assert.IsTrue( lines.TakeRepeat( out var taken ) );
		Assert.AreEqual( "a", taken.Message );
		Assert.AreEqual( 2, taken.Repeats );
		Assert.AreEqual( 0, lines.Count, "taken off to be written again" );
		Assert.IsFalse( lines.TakeRepeat( out _ ), "once" );
	}

	[TestMethod]
	public void ClearingDropsThePendingRepeat()
	{
		var lines = new ConsoleLines( 10 );
		lines.Add( Line( "a" ) );
		lines.Repeat( Line( "a" ) );
		lines.Clear();

		Assert.IsFalse( lines.RepeatPending );
		Assert.IsFalse( lines.TakeRepeat( out _ ) );
		Assert.IsFalse( lines.Repeat( Line( "a" ) ), "nothing to repeat" );
	}

	[TestMethod]
	public void EachOutputHasItsOwnLines()
	{
		var first = new ConsoleLines( 10 );
		var second = new ConsoleLines( 10 );
		first.Add( Line( "a" ) );
		first.Repeat( Line( "a" ) );

		// A second console (a dock opened again) clears and fills its own: the first still rewrites its own last line
		second.Clear();
		second.Add( Line( "b" ) );

		Assert.IsTrue( first.TakeRepeat( out var taken ) );
		Assert.AreEqual( "a", taken.Message );
		Assert.AreEqual( 1, second.Count );
		Assert.IsFalse( second.RepeatPending );
	}

	[TestMethod]
	public void KeepsTheMostShown()
	{
		var lines = new ConsoleLines( 3 );
		for ( var i = 0; i < 5; i++ ) lines.Add( Line( $"{i}" ) );
		Assert.AreEqual( 3, lines.Count );
		Assert.AreEqual( "2", lines[0].Message );
		Assert.AreEqual( "4", lines[2].Message );
	}
}
