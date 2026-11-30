using Sandbox.ShaderCompiler;
using System.IO;

namespace BorealisGpuTests;

/// <summary>
/// An offline compile's source as it's spelled on disk (<see cref="SlangCompiler.OnDiskCasing"/>), where the file system ignores
/// case: mixed-case folders and file names come back as they are on disk, each folder listed once however many paths go
/// through it. Where the file system doesn't ignore case the path is used as given, listing nothing. No device.
/// </summary>
[TestClass, DoNotParallelize]
public class OnDiskCasingTests
{
	[TestMethod]
	public void PathsAreSpelledAsOnDiskListingEachFolderOnce()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-casing-{Guid.NewGuid():N}" );
		var shaders = Path.Combine( folder, "MyGame", "Shaders" );
		Directory.CreateDirectory( shaders );
		File.WriteAllText( Path.Combine( shaders, "Water_Surface.shader" ), "" );
		File.WriteAllText( Path.Combine( shaders, "Sky.shader" ), "" );
		var insensitive = SlangCompiler.CaseInsensitiveFiles;
		try
		{
			// As the asset system names them: lowercase
			var lower = Path.Combine( folder, "mygame", "shaders" );
			SlangCompiler.CaseInsensitiveFiles = false;
			var listings = SlangCompiler.DiskNameListings;
			Assert.AreEqual( Path.Combine( lower, "sky.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( lower, "sky.shader" ) ), "as given where case matters" );
			Assert.AreEqual( listings, SlangCompiler.DiskNameListings, "nothing listed" );

			SlangCompiler.CaseInsensitiveFiles = true;
			Assert.AreEqual( Path.Combine( shaders, "Water_Surface.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( lower, "water_surface.shader" ) ) );
			var first = SlangCompiler.DiskNameListings - listings;
			Assert.IsTrue( first > 0, "folders listed" );

			// Another file in the same folders: listed already
			Assert.AreEqual( Path.Combine( shaders, "Sky.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( lower, "SKY.shader" ) ) );
			Assert.AreEqual( first, SlangCompiler.DiskNameListings - listings, "each folder listed once" );

			// A file made since is found, listing its folder again; past what exists, as given
			File.WriteAllText( Path.Combine( shaders, "New_One.shader" ), "" );
			Assert.AreEqual( Path.Combine( shaders, "New_One.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( lower, "new_one.shader" ) ) );
			Assert.AreEqual( Path.Combine( shaders, "missing", "x.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( lower, "missing", "x.shader" ) ) );
		}
		finally
		{
			SlangCompiler.CaseInsensitiveFiles = insensitive;
			Directory.Delete( folder, true );
		}
	}
}
