using System.Diagnostics;
using System.Threading;

namespace Borealis.Gpu;

public sealed partial class Device
{
	// Rare things the process did that touch the driver's memory or what the GPU may read (driver allocations and frees,
	// bulk frees of retired resources, block moves, the engine's collections after a close), kept apart from the submissions,
	// which only reach back a fraction of a second at a high frame rate, so a loss report shows the seconds before the GPU stopped
	readonly (string What, long Detail, long Ticks, int Thread)[] breadcrumbs = new (string, long, long, int)[1024];
	int breadcrumbNext;
	long breadcrumbsNoted;

	/// <summary>How far back a loss report lists breadcrumbs (<see cref="Breadcrumb"/>).</summary>
	public const double BreadcrumbSeconds = 40;

	/// <summary>
	/// Note something rare the process did, for loss reports (<see cref="DescribeBreadcrumbs"/>): listed with when it happened
	/// and on which thread, beside the submissions. <paramref name="what"/> is a constant; any thread.
	/// </summary>
	public void Breadcrumb( string what, long detail = 0 )
	{
		var ticks = Stopwatch.GetTimestamp();
		var thread = Environment.CurrentManagedThreadId;
		lock ( breadcrumbs )
		{
			breadcrumbs[breadcrumbNext] = (what, detail, ticks, thread);
			breadcrumbNext = (breadcrumbNext + 1) % breadcrumbs.Length;
			breadcrumbsNoted++;
		}
	}

	/// <summary>Breadcrumbs noted so far, for the tests.</summary>
	internal long BreadcrumbsNoted
	{
		get { lock ( breadcrumbs ) return breadcrumbsNoted; }
	}

	/// <summary>
	/// The breadcrumbs of the last <see cref="BreadcrumbSeconds"/>, oldest first, each with how long ago it was and its
	/// thread (the frame thread's marked), and the queues' last finished work for lining them up with the GPU's stop.
	/// </summary>
	public string DescribeBreadcrumbs()
	{
		var text = new System.Text.StringBuilder();
		var now = Stopwatch.GetTimestamp();
		var frames = Volatile.Read( ref frameThread );
		text.Append( $"breadcrumbs of the last {BreadcrumbSeconds:F0} s (frame thread {frames}):" );
		lock ( breadcrumbs )
		{
			var shown = 0;
			for ( int i = 0; i < breadcrumbs.Length; i++ )
			{
				var (what, detail, ticks, thread) = breadcrumbs[(breadcrumbNext + i) % breadcrumbs.Length];
				if ( what is null ) continue;
				var ago = Stopwatch.GetElapsedTime( ticks, now ).TotalMilliseconds;
				if ( ago > BreadcrumbSeconds * 1000 ) continue;
				text.Append( $"\n  {ago:F0} ms ago, thread {thread}{(thread == frames ? " (frame)" : "")}: {what} {detail}" );
				shown++;
			}

			if ( shown == 0 ) text.Append( " none" );
		}

		return text.ToString();
	}
}
