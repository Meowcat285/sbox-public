using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;

namespace FilesystemTests;

/// <summary>
/// A watched file system tells <see cref="BaseFileSystem.FileAppeared"/> of each file that appears in it, created or renamed
/// to its name, so what remembers a path as not found (the renderer's shaders) can look again.
/// </summary>
[TestClass]
public class FileAppearedTests
{
	static bool WaitFor( ConcurrentQueue<string> seen, string name ) =>
		SpinWait.SpinUntil( () => seen.Any( p => p.EndsWith( name, StringComparison.OrdinalIgnoreCase ) ), TimeSpan.FromSeconds( 10 ) );

	[TestMethod]
	public void CreatedAndRenamedFilesAppear()
	{
		var dir = Directory.CreateTempSubdirectory( "file-appeared-" );
		var seen = new ConcurrentQueue<string>();
		Action<string> appeared = seen.Enqueue;
		BaseFileSystem.FileAppeared += appeared;
		try
		{
			var fs = new LocalFileSystem( dir.FullName );
			fs.CreateDirectory( "shaders" );
			using var watch = fs.Watch();

			fs.WriteAllText( "shaders/dropped.shader", "// a shader" );
			Assert.IsTrue( WaitFor( seen, "dropped.shader" ), "a created file appears" );

			fs.WriteAllText( "shaders/saving.tmp", "// a shader" );
			fs.MoveFile( "shaders/saving.tmp", "shaders/saved.slang" );
			Assert.IsTrue( WaitFor( seen, "saved.slang" ), "a file renamed to its name appears" );

			fs.Dispose();
		}
		finally
		{
			BaseFileSystem.FileAppeared -= appeared;
			dir.Delete( true );
		}
	}
}
