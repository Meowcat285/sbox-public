using System.Runtime.InteropServices;

namespace Borealis;

/// <summary>
/// The CPU's physical cores, for sizing worker pools: <see cref="Environment.ProcessorCount"/> counts each core's SMT threads too,
/// and two workers on one core's threads each run at little over half speed.
/// </summary>
internal static class CpuCores
{
	/// <summary>Physical cores, or 0 where they aren't known (not Windows, or the query failed).</summary>
	public static int Physical { get; } = Count();

	static unsafe int Count()
	{
		if ( !OperatingSystem.IsWindows() ) return 0;
		try
		{
			uint length = 0;
			GetLogicalProcessorInformationEx( RelationProcessorCore, null, ref length );
			if ( length == 0 ) return 0;
			var buffer = new byte[length];
			fixed ( byte* start = buffer )
			{
				if ( !GetLogicalProcessorInformationEx( RelationProcessorCore, start, ref length ) ) return 0;

				// SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX records: Relationship (int), Size (uint), then the relation
				var cores = 0;
				for ( uint offset = 0; offset + 8 <= length; )
				{
					var size = *(uint*)(start + offset + 4);
					if ( size == 0 ) break;
					if ( *(int*)(start + offset) == RelationProcessorCore ) cores++;
					offset += size;
				}

				return cores;
			}
		}
		catch ( Exception e ) when ( e is DllNotFoundException or EntryPointNotFoundException )
		{
			return 0;
		}
	}

	const int RelationProcessorCore = 0;

	[DllImport( "kernel32.dll", SetLastError = true )]
	[return: MarshalAs( UnmanagedType.Bool )]
	static extern unsafe bool GetLogicalProcessorInformationEx( int relationship, byte* buffer, ref uint length );
}
