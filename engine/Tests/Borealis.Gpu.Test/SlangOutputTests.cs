using Sandbox.ShaderCompiler;
using System.IO;

namespace BorealisGpuTests;

/// <summary>
/// The compiled file a <c>.slang</c> ships as (<see cref="SlangOutput"/>): what's kept read in memory stays within a budget
/// and a failed read isn't remembered.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SlangOutputTests
{
	const string Text = "import sbox.surface;\n\n[Material]\nstruct Rock : ISurface\n{\n\tfloat Glow;\n}\n";

	string folder;
	long budget;

	[TestInitialize]
	public void Lay()
	{
		folder = Path.Combine( Path.GetTempPath(), $"borealis-slangoutput-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		budget = SlangOutput.Budget;
		SlangOutput.Release();
	}

	[TestCleanup]
	public void Clear()
	{
		SlangOutput.Budget = budget;
		SlangOutput.Release();
		Directory.Delete( folder, true );
	}

	/// <summary>A cache entry (<see cref="ShaderCacheFile"/>) whose payload is <paramref name="size"/> random bytes, which don't compress.</summary>
	static byte[] Entry( int size )
	{
		var payload = new byte[size];
		new Random( size ).NextBytes( payload );
		return ShaderCacheFile.Write( "key", [], w => w.Write( payload ) );
	}

	/// <summary>A compiled file at <paramref name="name"/> with one entry, <c>stage</c>, of <paramref name="size"/> bytes.</summary>
	string Compiled( string name, int size = 16 )
	{
		var path = Path.Combine( folder, name );
		SlangOutput.Write( path, "test", Text, true, [], [new KeyValuePair<string, byte[]>( "stage", Entry( size ) )], null, [(Path.GetFileNameWithoutExtension( name ) + ".slang", Text)] );
		return path;
	}

	[TestMethod]
	public void HeldFilesStayWithinTheBudget()
	{
		const int size = 1 << 20;
		SlangOutput.Budget = 3L * size;
		var paths = Enumerable.Range( 0, 8 ).Select( i => Compiled( $"game{i}.slang_c", size ) ).ToList();
		var first = SlangOutput.At( paths[0] );
		Assert.IsNotNull( first );
		foreach ( var path in paths ) Assert.IsNotNull( SlangOutput.At( path ) );

		Assert.IsTrue( SlangOutput.HeldBytes <= SlangOutput.Budget, $"held {SlangOutput.HeldBytes} bytes, budget {SlangOutput.Budget}" );
		Assert.IsTrue( SlangOutput.HeldBytes >= 2L * size, "the files asked for last are kept" );
		Assert.AreSame( SlangOutput.At( paths[^1] ), SlangOutput.At( paths[^1] ), "a file kept is read once" );

		var again = SlangOutput.At( paths[0] );
		Assert.AreNotSame( first, again, "the file asked for least recently was let go and is read again" );
		Assert.IsTrue( again.TryGet( "stage", out var bytes ) && bytes.Length > size );
		Assert.IsTrue( first.TryGet( "stage", out bytes ) && bytes.Length > size, "one let go still reads for whoever holds it" );
	}

	[TestMethod]
	public void FailedReadIsNotRemembered()
	{
		var path = Compiled( "held.slang_c" );
		using ( new FileStream( path, FileMode.Open, FileAccess.ReadWrite, FileShare.None ) )
		{
			Assert.IsNull( SlangOutput.At( path ), "held open by another writer: can't be read now" );
		}

		Assert.IsNotNull( SlangOutput.At( path ), "read once it's let go, the file unchanged" );
	}
}
