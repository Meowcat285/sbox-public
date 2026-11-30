namespace Editor;

/// <summary>
/// A console output's lines, one <see cref="LogEvent"/> per text block, and the repeats of its last line its text doesn't
/// show yet. Each output has its own: a second console, or one cleared, never rewrites another's line.
/// </summary>
internal sealed class ConsoleLines
{
	readonly List<LogEvent> events;
	readonly int max;

	public ConsoleLines( int max )
	{
		this.max = max;
		events = new( max + 1 );
	}

	public int Count => events.Count;

	public LogEvent this[int index] => events[index];

	/// <summary>Whether the last line has repeats its text doesn't show yet (<see cref="TakeRepeat"/>).</summary>
	public bool RepeatPending { get; private set; }

	public void Clear()
	{
		events.Clear();
		RepeatPending = false;
	}

	/// <summary>Add a line, dropping the oldest past the most shown (as the text drops its first block).</summary>
	public void Add( LogEvent e )
	{
		events.Add( e );
		if ( events.Count > max ) events.RemoveAt( 0 );
	}

	/// <summary>
	/// Count <paramref name="e"/> against the last line when it repeats it (same message, logger and stack): true when it
	/// did, and the line's text is then behind its count (<see cref="RepeatPending"/>).
	/// </summary>
	public bool Repeat( LogEvent e )
	{
		if ( events.Count == 0 ) return false;
		var last = events[^1];
		if ( last.Message != e.Message || last.Logger != e.Logger || last.Stack != e.Stack ) return false;

		e.Repeats = last.Repeats + 1;
		events[^1] = e;
		RepeatPending = true;
		return true;
	}

	/// <summary>
	/// Take off the last line to write again with its count, when its text is behind it: the caller removes its block (the
	/// one at <see cref="Count"/> after this) and adds the line back. False when nothing is pending or there are no lines.
	/// </summary>
	public bool TakeRepeat( out LogEvent e )
	{
		e = default;
		if ( !RepeatPending ) return false;
		RepeatPending = false;
		if ( events.Count == 0 ) return false;

		e = events[^1];
		events.RemoveAt( events.Count - 1 );
		return true;
	}
}
