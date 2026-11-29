using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Source2;
using Borealis.Source2.Materials;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BorealisGpuTests;

/// <summary>
/// The one admission budget content uploads share (<see cref="UploadBudget"/>), and what texture streaming admits by video
/// memory (<see cref="TextureStreamer.Admit"/>).
/// </summary>
[TestClass]
[DoNotParallelize]
public class UploadBudgetTests : GpuTest
{
	const long MiB = 1 << 20;

	/// <summary>
	/// A build growing a texture makes a whole new image beside the one it replaces, so video memory is charged the whole
	/// image until it's made, not what it adds to the resident bytes: charged the difference, a build of 8 MiB over a 2 MiB
	/// image left 4 MiB of a 10 MiB room for more growth, and the two overran it by the 2 MiB still held.
	/// </summary>
	[TestMethod]
	public void GrowthIsChargedItsWholeImage()
	{
		var (_, videoGrow, budgetGrow) = TextureStreamer.Admit( videoRoom: 10 * MiB, growMargin: 0, unmade: 8 * MiB, returning: 2 * MiB, budgetLeft: long.MaxValue / 4, budgetMargin: 0, growing: 6 * MiB, shrinking: 0 );
		Assert.AreEqual( 2 * MiB, videoGrow );
		Assert.IsTrue( budgetGrow > videoGrow, "no texture budget: video memory is what limits" );
	}

	/// <summary>
	/// The texture budget (<see cref="BackendDevice.TextureBudgetBytes"/>) is of resident bytes: a build is charged what it adds
	/// to them, so a texture that fits the budget once swapped in can still grow into it.
	/// </summary>
	[TestMethod]
	public void TextureBudgetIsChargedResidentBytes()
	{
		var (_, _, budgetGrow) = TextureStreamer.Admit( videoRoom: 1024 * MiB, growMargin: 0, unmade: 8 * MiB, returning: 2 * MiB, budgetLeft: 10 * MiB, budgetMargin: 0, growing: 6 * MiB, shrinking: 0 );
		Assert.AreEqual( 4 * MiB, budgetGrow );
	}

	/// <summary>
	/// Memory on its way back (images replacements replace, what's retiring) keeps mips from being given back for room that's
	/// coming anyway, but isn't room to grow into until it's free.
	/// </summary>
	[TestMethod]
	public void ReturningMemoryHoldsGiveBackButNotGrowth()
	{
		var (available, videoGrow, _) = TextureStreamer.Admit( videoRoom: -4 * MiB, growMargin: 0, unmade: 0, returning: 6 * MiB, budgetLeft: long.MaxValue / 4, budgetMargin: 0, growing: 0, shrinking: 0 );
		Assert.AreEqual( 2 * MiB, available, "nothing given back: 6 MiB is coming back for a 4 MiB shortfall" );
		Assert.IsTrue( videoGrow < 0, "and nothing grows meanwhile" );
	}

	/// <summary>
	/// Each use uploads up to its share of the frame, the frame's bytes (<see cref="UploadBudget.FrameBytes"/>) cap them
	/// together, and a new frame starts with nothing spent; frames a use spent its whole share in are counted.
	/// </summary>
	[TestMethod]
	public void UsesShareTheFrame()
	{
		var budget = new UploadBudget( Device );
		budget.BeginFrame();
		budget.SetShare( UploadUse.Models, 32 * MiB );
		budget.SetShare( UploadUse.Textures, 16 * MiB );
		Assert.AreEqual( 32 * MiB, budget.Room( UploadUse.Models ) );
		Assert.AreEqual( 0, budget.Room( UploadUse.Meshlets ), "a use with no share uploads nothing" );

		budget.Charge( UploadUse.Textures, 12 * MiB );
		Assert.AreEqual( 4 * MiB, budget.Room( UploadUse.Textures ), "what's left of its share" );
		budget.Charge( UploadUse.Textures, 4 * MiB );
		Assert.AreEqual( 0, budget.Room( UploadUse.Textures ), "its share spent" );
		Assert.AreEqual( 32 * MiB, budget.Room( UploadUse.Models ), "the frame's 48 MiB less the 16 spent" );

		budget.FrameBytes = 20 * MiB;
		budget.SetShare( UploadUse.Models, 32 * MiB );
		Assert.AreEqual( 4 * MiB, budget.Room( UploadUse.Models ), "a frame's bytes cap the uses together" );

		budget.BeginFrame();
		Assert.AreEqual( 1, budget.FramesAtShare( UploadUse.Textures ) );
		Assert.AreEqual( 0, budget.FramesAtShare( UploadUse.Models ) );
		Assert.AreEqual( 16 * MiB, budget.Room( UploadUse.Textures ) );
		Assert.AreEqual( 16 * MiB, budget.Uploaded( UploadUse.Textures ) );
		Assert.AreEqual( 16 * MiB, budget.StagingBytes, "last frame's bytes may still be read by the GPU (an estimate: not checked for completion)" );

		// What a worker holds for an upload to come counts as staging (or incoming, for an image) until it's let go
		budget.Hold( 3 * MiB, 5 * MiB );
		Assert.AreEqual( 19 * MiB, budget.StagingBytes );
		Assert.AreEqual( Device.ReplacingBytes + 5 * MiB, budget.IncomingBytes );
		budget.Release( 3 * MiB, 5 * MiB );
		Assert.AreEqual( 16 * MiB, budget.StagingBytes );
	}

	/// <summary>
	/// The peak of video memory in use covers what's made and freed between two frames' starts: a 64 MiB image made and
	/// destroyed with no frame between still shows in it (sampled at frames' starts it didn't).
	/// </summary>
	[TestMethod]
	public void PeakCoversWhatComesAndGoesBetweenFrames()
	{
		var budget = new UploadBudget( Device );
		budget.BeginFrame();
		budget.ResetPeak();
		var before = budget.PeakVideoUsed;
		var big = Device.CreateTexture( TextureInfo.Texture2D( 4096, 4096, Format.RGBA8Unorm, name: "Transient" ) );
		Device.Destroy( big );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Device.WaitIdle();
		Device.BeginFrame();
		budget.BeginFrame();
		Assert.IsTrue( budget.PeakVideoUsed >= before + (64L << 20), $"peak {budget.PeakVideoUsed >> 20} MiB, from {before >> 20} MiB" );
	}

	/// <summary>
	/// A build whose image a worker makes between the streamer seeing which builds have images and sampling the heap is
	/// charged in full as having none (the heap may or may not hold it yet), not in neither.
	/// </summary>
	[TestMethod]
	public void ABuildMadeWhileRoomIsMeasuredIsCharged()
	{
		var path = AStreamingTexture();
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		var streamer = backend.Streamer;
		var build = new TextureStreamer.Build { Texture = stream, Top = 0, Bytes = stream.BytesFrom( 0 ), Gpu = Device, Uploads = backend.Uploads, Read = new TaskCompletionSource<TextureFile>().Task };
		streamer.AddBuildForTests( build );
		var incoming = backend.Uploads.HeldIncomingBytes;
		streamer.BeforeVideoSample = () =>
		{
			if ( !build.Made ) build.Take( Device.CreateTexture( TextureInfo.Texture2D( texture.Width, texture.Height, Format.RGBA8Unorm, name: "Made meanwhile" ) ) );
		};

		backend.BeginFrame();
		Assert.IsTrue( build.Made );
		Assert.AreEqual( build.Bytes, streamer.LastUnmade, "charged as unmade: it had no image when the builds were looked at" );
		Assert.AreEqual( incoming + Device.MemorySizeOf( build.Image ), backend.Uploads.HeldIncomingBytes, "and counted as incoming once made" );

		streamer.BeforeVideoSample = null;
		backend.BeginFrame();
		Assert.AreEqual( 0, streamer.LastUnmade, "the next measure finds it made" );

		streamer.RemoveBuildForTests( build );
		build.LetGo();
		Device.Destroy( build.Image );
		Assert.AreEqual( incoming, backend.Uploads.HeldIncomingBytes );
		Device.WaitIdle();
	}

	/// <summary>
	/// A texture read ahead on a worker (a sky cube here) holds the image and staging it made there in the budget, as incoming and staging,
	/// until it's made; then they're let go.
	/// </summary>
	[TestMethod]
	public void ReadAheadHoldsItsImageUntilMade()
	{
		var root = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( root is null ) Missing.Content( "No game content" );
		string path = null;
		foreach ( var file in Directory.EnumerateFiles( Path.Combine( root, "materials" ), "*.vtex_c", SearchOption.AllDirectories ).Order( StringComparer.Ordinal ) )
		{
			if ( new FileInfo( file ).Length < 1 << 20 ) continue;
			var read = TextureFile.Load( file );
			if ( read.Format == Format.Unknown || read.Dimension == TextureDimension.Texture3D || read.MipBytes( 0 ) < 1 << 20 ) continue;
			path = Path.GetRelativePath( root, file ).Replace( '\\', '/' )[..^2];
			break;
		}

		if ( path is null ) Missing.Content( "No texture big enough to be made ahead" );

		// Staged ahead from a 1 MiB top mip, not 4: the core content has none that big
		var stageAhead = BackendDevice.StageAheadBytes;
		BackendDevice.StageAheadBytes = 1 << 20;
		try
		{
			ReadAhead( path );
		}
		finally
		{
			BackendDevice.StageAheadBytes = stageAhead;
		}
	}

	void ReadAhead( string path )
	{
		using var backend = new BackendDevice( Device );
		var (staging, incoming) = (backend.Uploads.HeldStagingBytes, backend.Uploads.HeldIncomingBytes);
		backend.BeginFrame();
		Assert.IsNull( backend.LoadTextureAsync( path, out var pending ) );
		Assert.IsTrue( pending );
		for ( int i = 0; i < 400 && backend.Uploads.HeldIncomingBytes == incoming; i++ ) Thread.Sleep( 5 );
		Assert.IsTrue( backend.Uploads.HeldIncomingBytes > incoming, "its image, made on the worker, is incoming" );
		Assert.IsTrue( backend.Uploads.HeldStagingBytes > staging, "and its staged mips staging" );
		Assert.IsTrue( backend.Uploads.StagingBytes >= backend.Uploads.HeldStagingBytes );

		object made = null;
		for ( int i = 0; i < 100 && made is null; i++ )
		{
			backend.BeginFrame();
			made = backend.LoadTextureAsync( path, out _ );
		}

		Assert.IsNotNull( made );
		Assert.AreEqual( incoming, backend.Uploads.HeldIncomingBytes, "made: no longer held" );
		Assert.AreEqual( staging, backend.Uploads.HeldStagingBytes );
		Device.WaitIdle();
	}

	/// <summary>
	/// A material made for a model or a sky (<see cref="BackendDevice.ModelMaterialAsync"/>) counts what its textures upload in
	/// the models' share, as a model does: a model made after it in the frame has that much less.
	/// </summary>
	[TestMethod]
	public void ModelMaterialsAreChargedToTheModelsShare()
	{
		var root = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( root is null ) Missing.Content( "No game content" );
		using var backend = new BackendDevice( Device );
		var uploaded = backend.Uploads.Uploaded( UploadUse.Models );
		foreach ( var file in Directory.EnumerateFiles( Path.Combine( root, "materials" ), "*.vmat_c", SearchOption.AllDirectories ).Order( StringComparer.Ordinal ).Take( 20 ) )
		{
			var path = Path.GetRelativePath( root, file ).Replace( '\\', '/' )[..^2];
			for ( int i = 0; i < 200; i++ )
			{
				backend.BeginFrame();
				backend.ModelMaterialAsync( path, out var pending );
				if ( !pending ) break;
				Thread.Sleep( 5 );
			}

			if ( backend.Uploads.Uploaded( UploadUse.Models ) > uploaded ) break;
		}

		Assert.IsTrue( backend.Uploads.Uploaded( UploadUse.Models ) > uploaded, "its textures' uploads were charged" );
		Device.WaitIdle();
	}

	static string AStreamingTexture()
	{
		var root = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( root is null ) Missing.Content( "No game content" );
		foreach ( var file in Directory.EnumerateFiles( Path.Combine( root, "materials" ), "*.vtex_c", SearchOption.AllDirectories ).Order( StringComparer.Ordinal ) )
		{
			if ( new FileInfo( file ).Length < 256 << 10 ) continue;
			if ( TextureStreamer.Streams( TextureFile.Load( file ) ) ) return Path.GetRelativePath( root, file ).Replace( '\\', '/' )[..^2];
		}

		Missing.Content( "No streaming textures in the core content" );
		return null;
	}
}
