using Borealis.Gpu;
using Borealis.Source2;
using Borealis.Source2.Materials;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Backend;

/// <summary>
/// A streamed texture's state: the mips it holds, those its draws ask for, and the materials that name it. Its
/// <see cref="BackendTexture"/> keeps its identity while its image is swapped for one of more or fewer mips.
/// </summary>
internal sealed class StreamedTexture
{
	public StreamedTexture( BackendTexture texture, string path, TextureFile file )
	{
		Texture = texture;
		Path = path;
		Mips = file.Mips;
		TailTop = file.TailTop;
		MaxSide = Math.Max( file.Width, file.Height );
		ResidentTop = file.TopMip;
		ResidentBytes = TextureStreamer.Bytes( file, file.TopMip );
		ResidentHash = file.ContentHash( file.TopMip );
		MipBytes = new long[file.Mips];
		Source = file.Source;
		for ( int mip = 0; mip < file.Mips; mip++ ) MipBytes[mip] = file.MipBytes( mip );
	}

	public BackendTexture Texture { get; }

	/// <summary>
	/// What the file stored for the mips its image holds, as they were read (<see cref="TextureFile.ContentHash"/>): a growth
	/// copies them from the image only when the file it reads now stores the same, not after it's been rebuilt. 0 unknown.
	/// </summary>
	public long ResidentHash { get; set; }
	public string Path { get; }
	public int Mips { get; }
	public int TailTop { get; }
	public int MaxSide { get; }
	public long[] MipBytes { get; }

	/// <summary>
	/// The file its mips are read from, as its tail's read found it (null for a package's, or not found yet): its finer mips'
	/// reads go straight there. Set by the workers reading its builds.
	/// </summary>
	public string Source;

	/// <summary>The finest mip its image holds.</summary>
	public int ResidentTop { get; set; }

	/// <summary>Bytes of its image.</summary>
	public long ResidentBytes { get; set; }

	/// <summary>The finest mip asked for in this window and the last; <see cref="int.MaxValue"/> for none.</summary>
	public int Asked = int.MaxValue, AskedBefore = int.MaxValue;

	/// <summary>Kept at every mip whatever is asked: something that doesn't ask (<see cref="BackendDevice.LoadTexture"/>) uses it.</summary>
	public bool Pinned
	{
		get => Volatile.Read( ref pinned );
		set
		{
			// Set on any thread, often again while it's pinned: newly pinned, its streamer looks at it again at its next update
			var was = Volatile.Read( ref pinned );
			Volatile.Write( ref pinned, value );
			if ( value && !was ) Volatile.Read( ref Rechecks )?.Enqueue( this );
		}
	}

	bool pinned;

	/// <summary>Where it's queued to be looked at again when it's pinned: its streamer's, once added.</summary>
	internal ConcurrentQueue<StreamedTexture> Rechecks;

	/// <summary>In its streamer's set of textures that may want finer mips than they hold.</summary>
	internal bool Growable;

	/// <summary>Gone from its streamer: its texture was disposed.</summary>
	internal bool Forgotten;

	/// <summary>Asks for this texture alone (the engine's <c>Texture.MarkUsed</c>), made the first time one comes.</summary>
	public MaterialAsks Asks
	{
		get
		{
			if ( Volatile.Read( ref asks ) is { } made ) return made;
			Interlocked.CompareExchange( ref asks, new MaterialAsks { Textures = [this] }, null );
			return asks;
		}
	}

	MaterialAsks asks;

	/// <summary>The streamer's frame it was last asked for in.</summary>
	public uint LastAsked { get; set; }

	/// <summary>When it was last asked for (or added), in <see cref="System.Diagnostics.Stopwatch"/> ticks.</summary>
	public long LastAskedTime { get; set; }

	/// <summary>
	/// When its finest resident mip was last asked for (or it was added, or grew), in <see cref="System.Diagnostics.Stopwatch"/>
	/// ticks: asked only for coarser mips for <see cref="TextureStreamer.IdleSeconds"/>, it gives the finer ones back.
	/// </summary>
	public long LastNeededTime { get; set; }

	/// <summary>A build in flight for it, or null.</summary>
	public TextureStreamer.Build Building { get; set; }

	/// <summary>
	/// The coarsest mip a build couldn't read, or -1.
	/// </summary>
	public int Unreadable { get; set; } = -1;

	/// <summary>
	/// The file the build that set <see cref="Unreadable"/> read (null for a package's), and its length then (-1 for none):
	/// once its path is found elsewhere or that file's length changes (a download went on), its finer mips are tried again.
	/// </summary>
	internal string UnreadableFile;

	/// <inheritdoc cref="UnreadableFile"/>
	internal long UnreadableLength = -1;

	/// <summary>The finest mip a build may start from: what it wants, coarser than any it couldn't read.</summary>
	public int Reachable => Math.Max( Wanted, Unreadable + 1 );

	/// <summary>The finest mip it wants: what was asked for lately, or its tail, no finer than <see cref="Coarsest"/>.</summary>
	public int Wanted => Pinned ? 0 : Math.Max( Math.Min( Math.Min( Asked, AskedBefore ), TailTop ), Coarsest );

	/// <summary>The finest mip it may hold unless it's pinned: the first no larger than its streamer's <see cref="TextureStreamer.MaxSide"/>.</summary>
	public int Coarsest;

	/// <summary>The first of its mips no larger than <paramref name="maxSide"/> (0 for any), at most its tail.</summary>
	public int CoarsestFor( int maxSide )
	{
		if ( maxSide <= 0 ) return 0;
		var top = 0;
		while ( top < TailTop && (MaxSide >> top) > maxSide ) top++;
		return top;
	}

	/// <summary>Bytes of an image of mips <paramref name="top"/> to the last.</summary>
	public long BytesFrom( int top )
	{
		long bytes = 0;
		for ( int mip = top; mip < Mips; mip++ ) bytes += MipBytes[mip];
		return bytes;
	}

	/// <summary>The coarsest mip a draw asking for <paramref name="size"/> texels needs (native's required texture size).</summary>
	public int TopFor( int size )
	{
		if ( size <= 0 ) return TailTop;
		var top = 0;
		while ( top < TailTop && (MaxSide >> (top + 1)) >= size ) top++;
		return top;
	}
}

/// <summary>Something that names textures in what it binds (a material), and is told when they go, so it binds defaults.</summary>
internal interface IStreamDependent
{
	/// <summary>A texture it names is gone: move its version on.</summary>
	void TexturesChanged();
}

/// <summary>
/// A material's asks: the largest texture size its draws asked for in a frame, and its streamed textures. Draws on any
/// thread ask; the streamer reads them at the start of the next frame.
/// </summary>
internal sealed class MaterialAsks
{
	long packed;
	StreamedTexture[] textures = [];

	/// <summary>The material's streamed textures.</summary>
	public StreamedTexture[] Textures
	{
		get => Volatile.Read( ref textures );
		set => Volatile.Write( ref textures, value ?? [] );
	}

	/// <summary>The size asked for in the last frame asked in.</summary>
	public int Size => (int)(uint)Volatile.Read( ref packed );

	/// <summary>Ask for <paramref name="size"/> texels this frame; the first ask of a frame queues it.</summary>
	public void Ask( TextureStreamer streamer, int size )
	{
		if ( Volatile.Read( ref textures ).Length == 0 ) return;

		var frame = streamer.Frame;
		while ( true )
		{
			var old = Volatile.Read( ref packed );
			var oldFrame = (uint)(old >> 32);
			var oldSize = (int)(uint)old;
			if ( oldFrame == frame && oldSize >= size ) return;

			var next = ((long)frame << 32) | (uint)Math.Max( size, oldFrame == frame ? oldSize : 0 );
			if ( Interlocked.CompareExchange( ref packed, next, old ) != old ) continue;
			if ( oldFrame != frame ) streamer.Queue( this );
			return;
		}
	}
}

/// <summary>
/// Texture streaming for the game window: material textures start as their tails (<see cref="TextureFile.Tail"/>) and get
/// the mips their draws ask for (<c>textureSize</c>, see <c>TextureSizes</c>) as new images built from the file on a
/// worker, uploaded a few each frame and swapped in whole. Textures grow while video memory has room and give mips back
/// when it runs short. Runs on the thread that begins frames. See docs/reference/borealis-gpu-path.md.
/// </summary>
internal sealed class TextureStreamer
{
	readonly BackendDevice device;
	readonly List<StreamedTexture> textures = new();
	readonly ConcurrentQueue<MaterialAsks> asked = new();
	readonly ConcurrentQueue<StreamedTexture> added = new();
	readonly List<ITextureSizeSource> sources = new();
	readonly Action<GpuMaterial, int> ask;
	readonly List<Build> builds = new();
	readonly List<StreamedTexture> candidates = new();

	// Textures that may want finer mips than they hold, kept across frames so a frame doesn't look at every texture. A
	// texture only comes to want more than it holds when it's added, asked for finer mips, pinned, or a build of it ends
	// (its mips or its unreadable mip move): those are touched, and join the set; the set drops what no longer wants more.
	// The ask window's rollover only ever makes textures want fewer mips.
	readonly List<StreamedTexture> growable = new();
	readonly List<StreamedTexture> touched = new();
	readonly ConcurrentQueue<StreamedTexture> rechecks = new();
	uint frame = 1;

	public TextureStreamer( BackendDevice device )
	{
		this.device = device;
		ask = device.AskTextures;
	}

	/// <summary>Take sizes from <paramref name="source"/> at the start of every <see cref="Update"/>, as draws' asks.</summary>
	public void AddSource( ITextureSizeSource source )
	{
		lock ( sources )
		{
			if ( !sources.Contains( source ) ) sources.Add( source );
		}
	}

	/// <summary>Stop taking sizes from <paramref name="source"/>: what it sized has gone with its render system.</summary>
	public void RemoveSource( ITextureSizeSource source )
	{
		lock ( sources ) sources.Remove( source );
	}

	/// <summary>Sources sizes are taken from, for tests.</summary>
	internal int SourceCount
	{
		get
		{
			lock ( sources ) return sources.Count;
		}
	}

	/// <summary>The frame draws are asking in.</summary>
	public uint Frame => Volatile.Read( ref frame );

	/// <summary>Frames in each of the two windows asks are kept over.</summary>
	public int WindowFrames { get; set; } = 60;

	/// <summary>Builds in flight at once.</summary>
	public int MaxBuilds { get; set; } = 16;

	/// <summary>Bytes of mips uploaded each frame.</summary>
	public long UploadBytesPerFrame { get; set; } = 16 << 20;

	/// <summary>
	/// Whether a loading screen hides the frames (<see cref="BackendDevice.Loading"/>): builds go <see cref="LoadingMaxBuilds"/> at
	/// once and upload <see cref="LoadingUploadBytesPerFrame"/> a frame, so what the first frame after a load asks for is there.
	/// </summary>
	public bool Loading { get; set; }

	/// <summary>Builds in flight at once behind a loading screen.</summary>
	public int LoadingMaxBuilds { get; set; } = 64;

	/// <summary>Bytes of mips uploaded each frame behind a loading screen.</summary>
	public long LoadingUploadBytesPerFrame { get; set; } = 128 << 20;

	int BuildsAtOnce => Loading ? Math.Max( LoadingMaxBuilds, MaxBuilds ) : MaxBuilds;

	/// <summary>Bytes a frame uploads at most, by itself: its share of its device's <see cref="UploadBudget"/>.</summary>
	internal long UploadBytes => Loading ? Math.Max( LoadingUploadBytesPerFrame, UploadBytesPerFrame ) : UploadBytesPerFrame;

	/// <summary>
	/// Frames of uploads that builds read and decode ahead of, at most: their mips wait in pooled arrays
	/// (<see cref="ContentBuffers"/>) until they're written, and more than the pool keeps would be made and let go again.
	/// </summary>
	public int FramesAhead { get; set; } = 2;

	/// <summary>A budget in bytes for streamed textures, or 0 for as much as video memory has room for.</summary>
	public long BudgetBytes { get; set; }

	/// <summary>
	/// The largest side streamed textures' mips may have, or 0 for any (the texture quality's): set on any thread, taken at the
	/// next <see cref="Update"/>, where textures holding finer mips start giving them back, a few builds at a time.
	/// </summary>
	public int MaxSide
	{
		get => Volatile.Read( ref maxSide );
		set
		{
			if ( Interlocked.Exchange( ref maxSide, value ) != value ) Volatile.Write( ref maxSideChanged, true );
		}
	}

	int maxSide;
	bool maxSideChanged, capping;

	/// <summary>Mips given back for a smaller <see cref="MaxSide"/>, for tests.</summary>
	public int CappedBack { get; private set; }

	/// <summary>Streamed textures.</summary>
	public int Count => textures.Count;

	/// <summary>Bytes of streamed textures' images.</summary>
	public long ResidentBytes { get; private set; }

	/// <summary>Bytes they'd take at the mips they want: summed when asked, as only the window's title and reports read it.</summary>
	public long WantedBytes
	{
		get
		{
			long wanted = 0;
			foreach ( var texture in textures ) wanted += texture.BytesFrom( Math.Min( texture.Wanted, texture.ResidentTop ) );
			return wanted;
		}
	}

	/// <summary>Builds in flight.</summary>
	public int BuildsInFlight => builds.Count;

	/// <summary>The most bytes of mips builds have had read or waiting to be written at once so far, for stats.</summary>
	public long PeakAheadBytes { get; private set; }

	/// <summary>Textures that want mips they don't hold and there's room for: what deterministic runs wait on.</summary>
	public int Waiting { get; private set; }

	/// <summary>Mips given back for room so far.</summary>
	public int GivenBack { get; private set; }

	/// <summary>
	/// Seconds a texture nothing asks for keeps mips finer than its tail with room to spare: after that they're given back,
	/// so what a map streamed in doesn't stay resident once the map has gone. Long enough that turning away from something
	/// and back doesn't stream it again.
	/// </summary>
	public double IdleSeconds { get; set; } = 30;

	/// <summary>Textures shrunk to their tail after going unasked for <see cref="IdleSeconds"/>, for tests and soaks.</summary>
	public int IdleGivenBack { get; private set; }

	/// <summary>Textures shrunk to the mips asked for after being asked only for coarser ones for <see cref="IdleSeconds"/>, for tests and soaks.</summary>
	public int FinerGivenBack { get; private set; }

	/// <summary>Bytes of an image of a file's mips from <paramref name="top"/>.</summary>
	public static long Bytes( TextureFile file, int top )
	{
		long bytes = 0;
		for ( int mip = Math.Max( top, 0 ); mip < file.Mips; mip++ ) bytes += file.MipBytes( mip );
		return bytes;
	}

	/// <summary>Whether a texture file streams: a 2D texture of one slice, with mips above its tail.</summary>
	public static bool Streams( TextureFile file ) => file.Dimension == TextureDimension.Texture2D && file.Slices == 1 && file.Format != Format.Unknown && file.TailTop > 0;

	/// <summary>
	/// Keep a texture read from a file that doesn't stream (too small to, read whole, a volume) where it can be moved out of a
	/// block being emptied, from the next <see cref="Update"/>. Any thread.
	/// </summary>
	public void Keep( BackendTexture texture ) => keptAdded.Enqueue( texture );

	readonly ConcurrentQueue<BackendTexture> keptAdded = new();
	readonly List<BackendTexture> kept = new();

	/// <summary>
	/// Keep a texture image the engine read from a file (<c>Texture.Load</c> of a <c>.vtex</c>, the view's lookup tables)
	/// where it can be moved out of a block being emptied, from the next <see cref="Update"/>: in <see cref="ImageLayout.ShaderRead"/>
	/// once made and never written again. It's content, and nothing else moves it: each block one was in stayed (a 16 MiB
	/// block for a 64 KiB table at the menu, three of them after a map). Forgotten once destroyed. Any thread.
	/// </summary>
	public void Keep( TextureHandle image ) => keptImagesAdded.Enqueue( image );

	readonly ConcurrentQueue<TextureHandle> keptImagesAdded = new();
	readonly List<TextureHandle> keptImages = new();

	/// <summary>Keep a texture made from a file's tail (or more) streaming, from the next <see cref="Update"/>. Any thread.</summary>
	public StreamedTexture Add( BackendTexture texture, string path, TextureFile file )
	{
		var streamed = new StreamedTexture( texture, path, file );
		added.Enqueue( streamed );
		return streamed;
	}

	internal void Queue( MaterialAsks asks ) => asked.Enqueue( asks );

	/// <summary>
	/// Once a frame, between frames: take the last frame's asks, finish builds whose files have been read (uploads go with
	/// the frame's next submission, in a <see cref="Device.DeferUploads"/> scope the caller holds), give mips back when
	/// room is short, and start builds for what's wanted.
	/// </summary>
	public void Update()
	{
		lock ( sources )
		{
			foreach ( var source in sources ) source.Take( ask );
		}

		var now = Frame;
		var updateTime = System.Diagnostics.Stopwatch.GetTimestamp();
		while ( keptAdded.TryDequeue( out var small ) ) kept.Add( small );
		while ( keptImagesAdded.TryDequeue( out var image ) ) keptImages.Add( image );
		if ( keptImages.Count > keptImagesLive * 2 + 64 ) ForgetDestroyedImages();
		while ( added.TryDequeue( out var texture ) )
		{
			texture.LastAskedTime = texture.LastNeededTime = updateTime;
			Volatile.Write( ref texture.Rechecks, rechecks );
			texture.Coarsest = texture.CoarsestFor( maxSide );
			textures.Add( texture );
			touched.Add( texture );
			ResidentBytes += texture.ResidentBytes;
		}

		if ( Volatile.Read( ref maxSideChanged ) )
		{
			Volatile.Write( ref maxSideChanged, false );
			var side = MaxSide;
			foreach ( var texture in textures )
			{
				var coarsest = texture.CoarsestFor( side );
				if ( coarsest < texture.Coarsest ) touched.Add( texture );
				texture.Coarsest = coarsest;
			}

			capping = true;
		}

		if ( now % (uint)Math.Max( WindowFrames, 1 ) == 0 )
		{
			foreach ( var texture in textures ) (texture.AskedBefore, texture.Asked) = (texture.Asked, int.MaxValue);
		}

		while ( asked.TryDequeue( out var asks ) )
		{
			var size = asks.Size;
			foreach ( var texture in asks.Textures )
			{
				var top = texture.TopFor( size );
				if ( top < texture.Asked )
				{
					texture.Asked = top;
					touched.Add( texture );
				}
				texture.LastAsked = now;
				texture.LastAskedTime = updateTime;
				if ( top <= texture.ResidentTop ) texture.LastNeededTime = updateTime;
			}
		}

		Volatile.Write( ref frame, now + 1 );

		Forget();
		if ( capping || now % IdleCheckFrames == 0 ) WithdrawCapped( capping );
		Upload();
		RecheckUnreadable( now );
		Measure();
		GiveBack();
		GiveBackIdle( now, updateTime );
		GiveBackCapped();
		MoveOutOfSparseBlocks();
		MoveOutOfDrainingBlocks();
		Start();
	}

	/// <summary>Frames between looks for textures idle for <see cref="IdleSeconds"/>: a look walks every streamed texture.</summary>
	const uint IdleCheckFrames = 16;

	// Textures unasked for IdleSeconds back to their tail, and those asked only for coarser mips than they hold for as long
	// back to what's asked, a few builds at a time, looked for every IdleCheckFrames frames
	void GiveBackIdle( uint frame, long now )
	{
		if ( IdleSeconds <= 0 || frame % IdleCheckFrames != 0 ) return;
		var idle = (long)(IdleSeconds * System.Diagnostics.Stopwatch.Frequency);
		foreach ( var texture in textures )
		{
			if ( texture.Pinned ) continue;
			if ( now - texture.LastAskedTime < idle )
			{
				// Asked for, but not for its finest mips lately (what it was near or saw closer before): down to what's asked, as
				// arriving where it's seen now would stream it. Only by this window's or the last's asks: one between asks is left
				// to the unasked rule below
				var wanted = texture.Wanted;
				if ( now - texture.LastNeededTime < idle || Math.Min( texture.Asked, texture.AskedBefore ) == int.MaxValue || wanted <= texture.ResidentTop
					|| builds.Count >= BuildsAtOnce || texture.Building is not null ) continue;
				StartBuild( texture, wanted, texture.BytesFrom( wanted ) );
				FinerGivenBack++;
				continue;
			}

			// The wall-clock idle timeout can expire before both frame-based ask windows roll over.
			texture.Asked = texture.AskedBefore = int.MaxValue;
			if ( builds.Count >= BuildsAtOnce || texture.Building is not null || texture.ResidentTop >= texture.TailTop ) continue;
			StartBuild( texture, texture.TailTop, texture.BytesFrom( texture.TailTop ) );
			IdleGivenBack++;
		}
	}

	// Textures whose new images wait to be swapped in (Device.Replace), with the mips, bytes and hash they held before
	readonly Dictionary<StreamedTexture, (TextureHandle Image, int Top, long Bytes, long Hash)> unpublished = new();
	readonly List<StreamedTexture> published = new();

	/// <summary>Replacements finer than a new cap taken back before they were swapped in (<see cref="WithdrawCapped"/>), for tests.</summary>
	public int CappedWithdrawn { get; private set; }

	/// <summary>
	/// Whether a texture's new image of mips from <paramref name="top"/> may still be swapped in: asked by the device on the
	/// thread that begins frames, so only what's safe to read there (its pin, the cap, its fixed sizes).
	/// </summary>
	Func<bool> PublishFor( StreamedTexture texture, int top ) => () => texture.Pinned || top >= texture.CoarsestFor( MaxSide );

	// The new images waiting to be swapped in that are finer than the cap now allows are taken back, the texture keeping the
	// image and residency it had; those swapped in since are forgotten
	void WithdrawCapped( bool capped )
	{
		if ( unpublished.Count == 0 ) return;
		var gpu = device.Gpu;
		foreach ( var (texture, before) in unpublished )
		{
			// Only the image the snapshot was taken for: once it's swapped in or another waits (a copy moving the texture out
			// of a draining block), the snapshot is of nothing live
			var handle = texture.Texture.Handle;
			if ( !texture.Texture.IsValid || !gpu.IsReplacingWith( handle, before.Image ) )
			{
				published.Add( texture );
				continue;
			}

			if ( !capped || texture.Pinned || texture.ResidentTop >= texture.Coarsest || !gpu.Withdraw( handle, before.Image ) ) continue;
			ResidentBytes += before.Bytes - texture.ResidentBytes;
			(texture.ResidentTop, texture.ResidentBytes, texture.ResidentHash) = (before.Top, before.Bytes, before.Hash);
			touched.Add( texture );
			published.Add( texture );
			CappedWithdrawn++;
		}

		foreach ( var texture in published ) unpublished.Remove( texture );
		published.Clear();
	}

	// After MaxSide shrank: textures holding mips finer than it allows go to its size, a few builds at a time, until none do
	void GiveBackCapped()
	{
		if ( !capping ) return;
		foreach ( var texture in textures )
		{
			if ( texture.Pinned || texture.ResidentTop >= texture.Coarsest ) continue;
			if ( builds.Count >= BuildsAtOnce || texture.Building is not null ) return;
			StartBuild( texture, texture.Coarsest, texture.BytesFrom( texture.Coarsest ) );
			CappedBack++;
		}

		capping = false;
	}

	/// <summary>
	/// Make the streamed textures in memory blocks that are mostly empty again elsewhere (<see cref="CompactSoon"/>), so the
	/// blocks drain and go back to the driver: after a map unloads, its survivors kept them. A pass goes over every texture
	/// once, a few builds at a time.
	/// </summary>
	public void CompactSoon()
	{
		// Once what was let go has been destroyed and idle textures have gone back to their tails (IdleSeconds), which
		// moves their memory too
		compactAt = 0;
		compactAfter = System.Diagnostics.Stopwatch.GetTimestamp() + (long)((Math.Max( IdleSeconds, 0 ) + 5) * System.Diagnostics.Stopwatch.Frequency);
		compacting = true;
	}

	/// <summary>Streamed textures made again out of mostly empty memory blocks, for soaks and tests.</summary>
	public int Compacted { get; private set; }

	/// <summary>How full a block has to be for what's in it to stay put when compacting.</summary>
	const double SparseBlock = 0.25;

	bool compacting;
	int compactAt;
	long compactAfter;

	void MoveOutOfSparseBlocks()
	{
		if ( !compacting || System.Diagnostics.Stopwatch.GetTimestamp() < compactAfter ) return;
		var gpu = device.Gpu;
		for ( ; compactAt < textures.Count && builds.Count < MaxBuilds; compactAt++ )
		{
			var texture = textures[compactAt];
			if ( texture.Building is not null || !texture.Texture.IsValid || !gpu.InSparseBlock( texture.Texture.Handle, SparseBlock ) ) continue;
			StartBuild( texture, texture.ResidentTop, texture.ResidentBytes );
			Compacted++;
		}

		if ( compactAt >= textures.Count ) compacting = false;
	}

	/// <summary>Bytes of textures copied out of blocks being emptied each frame, at most (<see cref="Device.InDrainingBlock"/>).</summary>
	public long MoveBytesPerFrame { get; set; } = 32 << 20;

	/// <summary>Textures looked at each frame for being in a block that's being emptied, while one is.</summary>
	public int MoveChecksPerFrame { get; set; } = 256;

	/// <summary>Textures copied out of blocks being emptied so far, and their bytes.</summary>
	public int Moved { get; private set; }

	/// <inheritdoc cref="Moved"/>
	public long MovedBytes { get; private set; }

	int moveAt;

	// While the allocator empties a block (defragmenting), streamed textures and those kept (Keep) in it are copied into
	// other blocks' room on the GPU and swapped in like a build's image, under the same handle and bindless index: the old
	// image goes once the frames using it are done
	void MoveOutOfDrainingBlocks()
	{
		var gpu = device.Gpu;
		var count = textures.Count + kept.Count + keptImages.Count;
		if ( !gpu.Defragmenting || count == 0 ) return;

		long moved = 0;
		var checks = Math.Min( count, MoveChecksPerFrame );
		for ( int i = 0; i < checks && moved < MoveBytesPerFrame; i++ )
		{
			if ( moveAt >= count ) moveAt = 0;
			var index = moveAt++;
			if ( index >= textures.Count + kept.Count )
			{
				// A destroyed image forgotten this pass shortened the list: the pass ends with it
				var image = index - textures.Count - kept.Count;
				if ( image < keptImages.Count ) moved += MoveImage( gpu, image );
				continue;
			}

			var streamed = index < textures.Count ? textures[index] : null;
			var texture = streamed?.Texture ?? kept[index - textures.Count];
			if ( streamed?.Building is not null || !texture.IsValid || gpu.IsReplacing( texture.Handle ) || !gpu.InDrainingBlock( texture.Handle ) ) continue;

			TextureHandle copy;
			try
			{
				copy = gpu.Relocate( texture.Handle, texture.Layout );
			}
			catch ( GpuException e ) when ( e.Result == OutOfDeviceMemory )
			{
				OutOfMemory( streamed?.ResidentTop ?? 0 );
				return;
			}

			if ( !copy.IsValid ) continue;
			// Swapped in with the next replacements (Device.ReplaceAfterSeconds, or once their bytes are due), not at the next
			// frame: each swap is a wait for the GPU, and a block drains over many frames anyway
			var bytes = gpu.MemorySizeOf( copy );
			texture.Swap( copy );
			moved += bytes;
			Moved++;
			MovedBytes += bytes;
		}
	}

	// One of keptImages out of a block being emptied, swapped in under its handle; the bytes copied. A destroyed one is
	// forgotten (the last takes its place, looked at on a later pass)
	long MoveImage( Device gpu, int index )
	{
		var image = keptImages[index];
		if ( !gpu.IsAlive( image ) )
		{
			keptImages[index] = keptImages[^1];
			keptImages.RemoveAt( keptImages.Count - 1 );
			return 0;
		}

		if ( gpu.IsReplacing( image ) || !gpu.InDrainingBlock( image ) ) return 0;

		TextureHandle copy;
		try
		{
			copy = gpu.Relocate( image, ImageLayout.ShaderRead );
		}
		catch ( GpuException e ) when ( e.Result == OutOfDeviceMemory )
		{
			return 0;
		}

		if ( !copy.IsValid ) return 0;
		gpu.Replace( image, copy );
		var bytes = gpu.MemorySizeOf( copy );
		Moved++;
		MovedBytes += bytes;
		return bytes;
	}

	// keptImages alive at the last look for destroyed ones, which goes once as many more have been added: a map's load and
	// unload each add and destroy their own
	int keptImagesLive;

	void ForgetDestroyedImages()
	{
		var gpu = device.Gpu;
		var live = 0;
		for ( int i = 0; i < keptImages.Count; i++ )
		{
			if ( gpu.IsAlive( keptImages[i] ) ) keptImages[live++] = keptImages[i];
		}

		keptImages.RemoveRange( live, keptImages.Count - live );
		keptImagesLive = live;
	}

	/// <summary>Engine images kept to be moved (<see cref="Keep(TextureHandle)"/>), for the tests.</summary>
	internal int KeptImages => keptImages.Count;

	// The device's textures disposed at the last look for disposed ones
	int disposedSeen = -1;

	/// <summary>Looks for disposed textures so far, for the tests: one after each frame a texture of the device's was disposed in.</summary>
	public int ForgetScans { get; private set; }

	// Textures disposed since: looked for only once a texture of the device's has been disposed since the last look
	void Forget()
	{
		var disposed = Volatile.Read( ref device.TexturesDisposed );
		if ( disposed == disposedSeen ) return;
		disposedSeen = disposed;
		ForgetScans++;
		kept.RemoveAll( static texture => !texture.IsValid );
		for ( int i = textures.Count - 1; i >= 0; i-- )
		{
			var texture = textures[i];
			if ( texture.Texture.IsValid ) continue;
			ResidentBytes -= texture.ResidentBytes;
			texture.Forgotten = true;
			textures.RemoveAt( i );
		}
	}

	/// <summary>A new image of a texture's mips from <see cref="Top"/>: read on a worker, then made and uploaded over frames, then swapped in.</summary>
	internal sealed class Build
	{
		public StreamedTexture Texture;
		public int Top;
		public long Bytes;
		public ContentFiles Content;
		public Task<TextureFile> Read;
		public TextureHandle Image;
		public int NextMip = -1;

		/// <summary>The block row of <see cref="NextMip"/> to write next: a mip larger than a frame's bytes goes over several.</summary>
		public int NextRow;

		/// <summary>
		/// The first mip its read leaves undecoded: those the texture holds already, which a growth copies from its image
		/// (<see cref="CopyResidentMips"/>); decoded on the frame's thread only if the copy can't be made after all.
		/// </summary>
		public int UndecodedFrom = int.MaxValue;

		/// <summary>The device its image is made on, on the worker that reads it.</summary>
		public Device Gpu;

		/// <summary>The budget its image is counted in (<see cref="UploadBudget.Hold"/>) from when it's made until it's swapped in or dropped.</summary>
		public UploadBudget Uploads;

		/// <summary>Bytes of its image counted in <see cref="Uploads"/>, until swapped in or dropped.</summary>
		public long HeldBytes;

		volatile bool made;

		/// <summary>
		/// Whether its image has been made (on the worker that read it, or the frame's thread), set once <see cref="Image"/>
		/// holds it: read before the heap is sampled, an image made since is still charged in full (<see cref="Measure"/>).
		/// </summary>
		public bool Made => made;

		/// <summary>
		/// Take <paramref name="image"/> as its image, counted as incoming until it's swapped in or dropped: in place of the
		/// <paramref name="reserved"/> bytes a worker reserved for it (<see cref="UploadBudget.TryHold"/>), or on top.
		/// </summary>
		public void Take( TextureHandle image, long reserved = 0 )
		{
			Image = image;
			HeldBytes = Gpu.MemorySizeOf( image );
			Uploads?.Hold( 0, HeldBytes - reserved );
			made = true;
		}

		/// <summary>Its image is swapped in or dropped: no longer incoming here (a swap counts it as replacing).</summary>
		public void LetGo()
		{
			Uploads?.Release( 0, HeldBytes );
			HeldBytes = 0;
		}

		/// <summary>Its image couldn't be made: video memory is full.</summary>
		public bool OutOfMemory;

		/// <summary>When its read didn't give its mips: the file it read and its length then (<see cref="StreamedTexture.UnreadableFile"/>).</summary>
		public string ReadFrom;

		/// <inheritdoc cref="ReadFrom"/>
		public long ReadLength = -1;

		/// <summary>
		/// On a worker: the texture's mips from <see cref="Top"/>, pooled until they're uploaded, and the image they go in. A
		/// big image is an allocation of its own from the driver, which takes milliseconds: not on the frame's thread.
		/// </summary>
		public static readonly Func<object, TextureFile> ReadFile = static state =>
		{
			var build = (Build)state;
			TextureFile file = null;
			long length = -1;
			try
			{
				file = ReadMips( build.Content, build.Texture.Path, build.Top, ref build.Texture.Source, out length, build.UndecodedFrom );

				// Between the read and the failure being noted: where a download that completes meanwhile would be seen if the
				// failure looked the file up afresh
				ReadForTests?.Invoke( build.Texture.Source );
			}
			finally
			{
				// The file as it was when it was read: a download that grows it meanwhile is a change the recheck sees
				if ( file is null || file.TopMip != build.Top ) (build.ReadFrom, build.ReadLength) = (build.Texture.Source, length);
			}

			if ( file is null || file.TopMip != build.Top ) return file;

			// The mips left undecoded for a copy the file no longer allows (rebuilt since the image was made): decoded here, on
			// the worker, so a bad one fails the read rather than the frame that writes it
			if ( build.UndecodedFrom < file.Mips && file.ContentHash( build.UndecodedFrom ) != build.Texture.ResidentHash )
			{
				try
				{
					file.Decode();
				}
				catch ( InvalidDataException )
				{
					file.Release();
					return null;
				}
			}

			// Its image made here only with room among what workers hold (UploadBudget.TryHold); without, the frame makes it
			if ( build.Gpu is null || build.Uploads?.TryHold( 0, build.Bytes ) == false ) return file;
			var reserved = build.Uploads is null ? 0 : build.Bytes;
			try
			{
				build.Take( file.CreateEmpty( build.Gpu, build.Texture.Path ), reserved );
				reserved = 0;
			}
			catch ( GpuException e ) when ( e.Result == OutOfDeviceMemory )
			{
				build.OutOfMemory = true;
			}
			catch ( NotSupportedException )
			{
				// Made again on the frame's thread, which reports it
			}
			finally
			{
				if ( reserved > 0 ) build.Uploads.Release( 0, reserved );
			}

			return file;
		};

		/// <summary>The file it read, if it has, its mips given back: once they're uploaded, or it's dropped. The bytes it decoded.</summary>
		public long Release()
		{
			if ( Read is not { IsCompletedSuccessfully: true, Result: { } file } ) return 0;
			file.Release();
			return file.DecodedBytes;
		}
	}

	/// <summary>Bytes the last <see cref="Update"/> uploaded.</summary>
	public long Uploaded { get; private set; }

	void Upload()
	{
		var gpu = device.Gpu;
		long uploaded = 0;
		Uploaded = 0;
		var uploads = device.Uploads;
		var most = uploads.Share( UploadUse.Textures ) > 0 ? uploads.Room( UploadUse.Textures ) : UploadBytes;
		for ( int i = 0; i < builds.Count && uploaded < most; i++ )
		{
			var build = builds[i];
			if ( !build.Read.IsCompleted ) continue;

			var texture = build.Texture;
			if ( !texture.Pinned && build.Top < texture.Coarsest )
			{
				Drop( build, i-- );
				continue;
			}

			if ( !texture.Texture.IsValid || !build.Read.IsCompletedSuccessfully || build.Read.Result is not { } file || file.TopMip != build.Top )
			{
				if ( texture.Texture.IsValid ) Failed( texture, build );
				Drop( build, i-- );
				continue;
			}

			if ( build.NextMip < 0 && build.OutOfMemory )
			{
				OutOfMemory( build.Top );
				Drop( build, i-- );
				continue;
			}

			if ( build.NextMip < 0 )
			{
				try
				{
					if ( !build.Made ) build.Take( file.CreateEmpty( gpu, texture.Path ) );
				}
				catch ( GpuException e ) when ( e.Result == OutOfDeviceMemory )
				{
					// Video memory is full: the texture keeps the mips it has, and nothing grows until room is measured again
					OutOfMemory( build.Top );
					Drop( build, i-- );
					continue;
				}

				build.NextMip = file.Mips - 1;

				// Growing: the mips it holds are copied from its image on the GPU, not decoded and written from the file again
				if ( CopyResidentMips && build.Top < texture.ResidentTop && HoldsResidentMips( gpu, texture, file ) )
				{
					var held = file.Mips - texture.ResidentTop;
					CopiedBytes += gpu.CopyMips( texture.Texture.Handle, texture.Texture.Layout, 0, build.Image, texture.ResidentTop - build.Top, held );
					MipsCopied += held;
					build.NextMip = texture.ResidentTop - 1;
				}
			}

			// Coarsest first, so a build spread over frames leaves its largest mip for last; a mip larger than what's left of
			// the frame's bytes goes a band of rows at a time, so the frame stays within them (a row at least, when nothing
			// else has gone this frame, so a share smaller than a row still gets there)
			// A mip decoded here (one left for a copy that couldn't be made after all) that turns out bad fails the build, not the
			// frame: the texture keeps the image it has
			var bad = false;
			while ( build.NextMip >= build.Top )
			{
				int rows;
				long bytes;
				try
				{
					rows = file.WriteRows( gpu, build.Image, build.NextMip, build.NextRow, most - uploaded, uploaded == 0, out bytes );
				}
				catch ( InvalidDataException )
				{
					bad = true;
					break;
				}

				uploaded += bytes;
				build.NextRow += rows;
				if ( build.NextRow < file.MipRows( build.NextMip ) ) break;
				build.NextRow = 0;
				build.NextMip--;
			}

			if ( bad )
			{
				Failed( texture, build );
				Drop( build, i-- );
				continue;
			}

			Uploaded = uploaded;
			if ( build.NextMip >= build.Top ) continue;

			// Every mip written with the frame's next submission, ahead of anything that samples it; the writes copied them
			file.Release();
			DecodedBytes += file.DecodedBytes;
			// Swapped in with a coming device frame: what it holds until then is kept with the image, to go back to if the cap
			// falls below it first (WithdrawCapped), and the device holds it back meanwhile unless it's pinned. A build swapped in
			// over one of its own still waiting keeps that one's snapshot of what's live
			var handle = texture.Texture.Handle;
			unpublished[texture] = unpublished.TryGetValue( texture, out var waiting ) && gpu.IsReplacingWith( handle, waiting.Image )
				? waiting with { Image = build.Image }
				: (build.Image, texture.ResidentTop, texture.ResidentBytes, texture.ResidentHash);
			ResidentBytes += build.Bytes - texture.ResidentBytes;
			build.LetGo();
			texture.Texture.Swap( build.Image, PublishFor( texture, build.Top ) );
			if ( build.Top < texture.ResidentTop ) texture.LastNeededTime = System.Diagnostics.Stopwatch.GetTimestamp();
			texture.ResidentTop = build.Top;
			texture.ResidentBytes = build.Bytes;
			texture.ResidentHash = file.ContentHash( build.Top );
			texture.Building = null;
			touched.Add( texture );
			builds.RemoveAt( i-- );
		}

		uploads.Charge( UploadUse.Textures, uploaded );
		WrittenBytes += uploaded;
	}

	/// <summary>
	/// Whether a build growing a texture copies the mips it already holds from its image on the GPU (on), rather than reading
	/// them from the file again with the finer ones and writing them all (off: <c>-borealisgpu-nomipcopy</c>).
	/// </summary>
	public bool CopyResidentMips { get; set; } = true;

	/// <summary>Mips builds copied from the images they replace (<see cref="CopyResidentMips"/>) so far, and their bytes.</summary>
	public long MipsCopied { get; private set; }

	/// <inheritdoc cref="MipsCopied"/>
	public long CopiedBytes { get; private set; }

	/// <summary>Bytes builds wrote from their files so far.</summary>
	public long WrittenBytes { get; private set; }

	/// <summary>Bytes of compressed mips builds decoded so far (<see cref="TextureFile.DecodedBytes"/>): a growth decodes only the mips it doesn't copy.</summary>
	public long DecodedBytes { get; private set; }

	// Whether the texture's image is the one its resident mips say, of what the file stores now: not when a swap is still
	// waiting (its image is the one before), when it's been made again some other way, or when the file has changed
	static bool HoldsResidentMips( Device gpu, StreamedTexture texture, TextureFile file )
	{
		// The file stores what the image holds: not rebuilt since (same size and format, other pixels), nor unknown
		if ( texture.ResidentHash == 0 || texture.ResidentHash != file.ContentHash( texture.ResidentTop ) ) return false;
		var handle = texture.Texture.Handle;
		if ( !texture.Texture.IsValid || texture.Texture.Layout == ImageLayout.Undefined || gpu.IsReplacing( handle ) ) return false;
		var info = gpu.InfoOf( handle );
		return info.Mips == file.Mips - texture.ResidentTop && info.Width == Math.Max( file.Width >> texture.ResidentTop, 1 ) && info.Height == Math.Max( file.Height >> texture.ResidentTop, 1 ) && info.Format == file.Format;
	}

	const int OutOfDeviceMemory = -2;

	/// <summary>Builds whose image couldn't be made because video memory was full, so far.</summary>
	public int OutOfMemoryBuilds { get; private set; }

	uint growAfter;

	// A build's image didn't fit video memory: measure again at once and start no growth for a window of frames, so what's
	// resident gives mips back (GiveBack) instead of more being asked for
	void OutOfMemory( int top )
	{
		OutOfMemoryBuilds++;
		device.Gpu.ReplaceSoon();
		growAfter = Frame + (uint)Math.Max( WindowFrames, 1 );
		if ( OutOfMemoryBuilds == 1 ) Console.Error.WriteLine( $"Borealis.Gpu: streaming: video memory is full, so textures keep fewer mips (a build from mip {top} was dropped)" );
	}

	// A texture whose file couldn't give mips from top: not tried from there or finer again until its file changes, said once
	void Failed( StreamedTexture texture, Build build )
	{
		var top = build.Top;
		texture.Unreadable = Math.Max( texture.Unreadable, top );
		(texture.UnreadableFile, texture.UnreadableLength) = (build.ReadFrom, build.ReadLength);
		if ( !unreadable.Contains( texture ) ) unreadable.Add( texture );
		ReadFailures++;
		if ( !reportedUnreadable.Add( texture.Path ) ) return;
		Console.Error.WriteLine( $"Borealis.Gpu: streaming {texture.Path}: its file can't give mips from {top}; it keeps the mips it has" );
	}

	readonly HashSet<string> reportedUnreadable = new( StringComparer.OrdinalIgnoreCase );

	// Textures with mips their file couldn't give, looked at again each window on a worker (finding a file makes paths, and
	// asks the file system): those whose file has changed since come back through readable, to be tried again
	readonly List<StreamedTexture> unreadable = new();
	readonly ConcurrentQueue<StreamedTexture> readable = new();
	StreamedTexture[] rechecking = [];
	int recheckCount;
	Task<bool> recheck;

	/// <summary>Textures whose finer mips were tried again because their file changed after a read of it failed, so far.</summary>
	public int UnreadableRetried { get; private set; }

	/// <summary>Called on the worker once a build has read its file (the file it read), for the tests to change it then.</summary>
	internal static Action<string> ReadForTests;

	/// <summary>Called before each read of a file's start in <see cref="ReadMips(ContentFiles, string, int, ref string, out long, int)"/> (the path, which read), for the tests.</summary>
	internal static Action<string, int> PrefixReadForTests;

	/// <summary>Textures the last recheck's snapshot still holds: none once it's done, so nothing unloaded is kept.</summary>
	internal int RecheckingHeld
	{
		get
		{
			var held = 0;
			foreach ( var texture in rechecking ) held += texture is null ? 0 : 1;
			return held;
		}
	}

	/// <summary>Whether a recheck of unreadable textures' files is running.</summary>
	internal bool Rechecking => recheck is { IsCompleted: false };

	/// <summary>A file and its length, or no file and -1 when it's not there (or not named).</summary>
	static (string File, long Length) LengthOf( string file )
	{
		if ( file is null ) return (null, -1);
		var info = new FileInfo( file );
		return info.Exists ? (file, info.Length) : (file, -1);
	}

	// On a worker: which textures' files have changed since a read of them failed
	static readonly Func<object, bool> RecheckFiles = static state =>
	{
		var streamer = (TextureStreamer)state;
		var content = streamer.device.Content;
		try
		{
			for ( int i = 0; i < streamer.recheckCount; i++ )
			{
				var texture = streamer.rechecking[i];
				streamer.rechecking[i] = null;
				var (file, length) = LengthOf( content.Find( texture.Path ) );
				if ( file != texture.UnreadableFile || length != texture.UnreadableLength ) streamer.readable.Enqueue( texture );
			}
		}
		finally
		{
			// Nothing kept past the look: a texture unloaded meanwhile goes
			Array.Clear( streamer.rechecking, 0, streamer.recheckCount );
		}

		return true;
	};

	// Textures whose file changed may reach their finer mips again, through the file as it's found now; once a window, the
	// files of those that can't are looked at again
	void RecheckUnreadable( uint now )
	{
		while ( readable.TryDequeue( out var texture ) )
		{
			if ( texture.Forgotten || texture.Unreadable < 0 ) continue;
			texture.Unreadable = -1;
			texture.Source = null;
			(texture.UnreadableFile, texture.UnreadableLength) = (null, -1);
			unreadable.Remove( texture );
			UnreadableRetried++;
			touched.Add( texture );
		}

		if ( unreadable.Count == 0 || now % (uint)Math.Max( WindowFrames, 1 ) != 0 || recheck is { IsCompleted: false } ) return;
		unreadable.RemoveAll( static texture => texture.Forgotten || texture.Unreadable < 0 );
		if ( unreadable.Count == 0 ) return;
		if ( rechecking.Length < unreadable.Count ) rechecking = new StreamedTexture[unreadable.Count * 2];
		unreadable.CopyTo( rechecking );
		recheckCount = unreadable.Count;
		recheck = BackendDevice.Read( RecheckFiles, this );
	}

	/// <summary>Builds whose file couldn't be read so far.</summary>
	public int ReadFailures { get; private set; }

	/// <summary>Builds started so far.</summary>
	public int BuildsStarted { get; private set; }

	/// <summary>
	/// Before the device goes: wait for the builds being read (their workers make images on it) and destroy the images of
	/// those not swapped in.
	/// </summary>
	public void Finish()
	{
		for ( int i = builds.Count - 1; i >= 0; i-- )
		{
			var build = builds[i];
			try
			{
				build.Read?.Wait();
			}
			catch ( AggregateException )
			{
				// A read that failed made nothing
			}

			Drop( build, i );
		}
	}

	void Drop( Build build, int index )
	{
		DecodedBytes += build.Release();
		build.LetGo();
		if ( build.Image.IsValid ) device.Gpu.Destroy( build.Image );
		build.Texture.Building = null;
		touched.Add( build.Texture );
		builds.RemoveAt( index );
	}

	// What there's room for: video memory's room now (under UploadBudget.HeadroomBytes), less what builds have still to
	// allocate, and the texture budget's, by resident bytes. A build's image is memory beside the image
	// it replaces until the swap and the GPU is done with the old one, so growth is charged its whole image, not the
	// difference (charged so, builds started together overran the room by the images they replace); what's on its way back
	// (the images builds and replacements replace, and what's retiring) counts only against giving more back.
	void Measure()
	{
		// Which builds have no image yet, before the heap is sampled: one a worker makes in between is in the sample and
		// charged in full as unmade too, rather than in neither
		var uploads = device.Uploads;
		long unmade = 0, replaced = 0, growing = 0, shrinking = 0;
		foreach ( var build in builds )
		{
			if ( !build.Made ) unmade += build.Bytes;
			replaced += build.Texture.ResidentBytes;
			var change = build.Bytes - build.Texture.ResidentBytes;
			if ( change > 0 ) growing += change;
			else shrinking -= change;
		}

		LastUnmade = unmade;
		BeforeVideoSample?.Invoke();

		// Taken now rather than as the frame began: images this frame's uploads made on this thread are in it
		var (used, budget) = device.Gpu.DeviceLocalMemory();
		var videoRoom = budget - used - Math.Max( uploads.HeadroomBytes, budget / 10 );

		var textureBudget = BudgetBytes;
		var budgetLeft = textureBudget > 0 ? textureBudget - ResidentBytes : long.MaxValue / 4;
		var budgetMargin = textureBudget > 0 ? textureBudget / 10 : 0;
		(available, videoGrow, budgetGrow) = Admit( videoRoom, budget / 10, unmade, replaced + uploads.RetiringBytes, budgetLeft, budgetMargin, growing, shrinking );
	}

	/// <summary>Bytes of builds the last <see cref="Measure"/> charged as having no image yet, for tests.</summary>
	internal long LastUnmade { get; private set; }

	/// <summary>Run between seeing which builds have images and sampling the heap, for tests that make one in between.</summary>
	internal Action BeforeVideoSample { get; set; }

	/// <summary>A build in flight a test made by hand (<see cref="BeforeVideoSample"/>), or forgotten again.</summary>
	internal void AddBuildForTests( Build build ) => builds.Add( build );

	/// <inheritdoc cref="AddBuildForTests"/>
	internal void RemoveBuildForTests( Build build ) => builds.Remove( build );

	/// <summary>
	/// What streaming has room for: <c>Available</c> below 0 gives mips back; a build grows a texture while its whole new image
	/// fits <c>VideoGrow</c> and what it adds to the resident bytes fits <c>BudgetGrow</c>. <paramref name="videoRoom"/> is
	/// video memory's room now (what's allocated is in it), <paramref name="unmade"/> the bytes of builds' images not made yet,
	/// <paramref name="returning"/> memory that comes back once swaps are done and the GPU has finished with it;
	/// <paramref name="budgetLeft"/> is the texture budget's room by resident bytes, and <paramref name="growing"/> and
	/// <paramref name="shrinking"/> what builds change those by.
	/// </summary>
	internal static (long Available, long VideoGrow, long BudgetGrow) Admit( long videoRoom, long growMargin, long unmade, long returning, long budgetLeft, long budgetMargin, long growing, long shrinking )
	{
		var left = videoRoom - unmade;
		var available = Math.Min( left + returning, budgetLeft - growing + shrinking );
		return (available, left - growMargin, budgetLeft - budgetMargin - growing);
	}

	long available, videoGrow, budgetGrow;

	/// <summary>Room for growth this frame: the less of video memory's and the texture budget's (<see cref="Admit"/>).</summary>
	long GrowAvailable => Math.Min( videoGrow, budgetGrow );

	// Give back mips from textures this window hasn't asked for first, then from those with spare mips.
	void GiveBack()
	{
		if ( available >= 0 ) return;

		candidates.Clear();
		foreach ( var texture in textures )
		{
			if ( texture.Building is null && !texture.Pinned && texture.ResidentTop < texture.TailTop ) candidates.Add( texture );
		}

		candidates.Sort( static ( a, b ) =>
		{
			var aAsked = a.Asked != int.MaxValue;
			var bAsked = b.Asked != int.MaxValue;
			if ( aAsked != bAsked ) return aAsked ? 1 : -1;
			var aSpare = a.ResidentTop < a.Wanted;
			var bSpare = b.ResidentTop < b.Wanted;
			if ( aSpare != bSpare ) return aSpare ? -1 : 1;
			return a.LastAsked.CompareTo( b.LastAsked );
		} );

		foreach ( var texture in candidates )
		{
			if ( available >= 0 || builds.Count >= BuildsAtOnce ) break;
			var top = texture.ResidentTop < texture.Wanted ? texture.Wanted : texture.ResidentTop + 1;
			var bytes = texture.BytesFrom( top );
			available += texture.ResidentBytes - bytes;
			StartBuild( texture, top, bytes );
			GivenBack++;
		}
	}

	// Builds for textures that want finer mips than they hold, largest shortfall first, while there's room above the margin
	void Start()
	{
		candidates.Clear();
		while ( rechecks.TryDequeue( out var pinned ) ) touched.Add( pinned );
		foreach ( var texture in touched )
		{
			if ( texture.Growable || texture.Forgotten ) continue;
			texture.Growable = true;
			growable.Add( texture );
		}

		touched.Clear();
		if ( Frame < growAfter || GrowAvailable <= 0 )
		{
			Waiting = builds.Count;
			return;
		}

		// What still wants finer mips than it holds and isn't being built; the rest leave the set until they're touched again
		var still = 0;
		for ( int i = 0; i < growable.Count; i++ )
		{
			var texture = growable[i];
			if ( !texture.Forgotten && texture.Building is null && texture.Reachable < texture.ResidentTop )
			{
				growable[still++] = texture;
				candidates.Add( texture );
			}
			else
			{
				// A build's end touches its texture again
				texture.Growable = false;
			}
		}

		growable.RemoveRange( still, growable.Count - still );

		var waiting = 0;
		if ( candidates.Count > 0 )
		{
			candidates.Sort( static ( a, b ) =>
			{
				var shortfall = (b.ResidentTop - b.Reachable).CompareTo( a.ResidentTop - a.Reachable );
				return shortfall != 0 ? shortfall : b.LastAsked.CompareTo( a.LastAsked );
			} );

			// Mips read or waiting to be written
			long ahead = 0;
			foreach ( var build in builds ) ahead += build.Bytes;

			waiting = AdmitGrowth( candidates, ref videoGrow, ref budgetGrow, builds.Count, BuildsAtOnce, ref ahead, UploadBytes * FramesAhead, admitted );
			foreach ( var (texture, top, bytes) in admitted ) StartBuild( texture, top, bytes );
			admitted.Clear();
			PeakAheadBytes = Math.Max( PeakAheadBytes, ahead );
		}

		Waiting = waiting + builds.Count;
	}

	// The growths one admission pass starts (AdmitGrowth)
	readonly List<(StreamedTexture Texture, int Top, long Bytes)> admitted = new();

	/// <summary>
	/// One admission pass over textures that want finer mips, in order: each grows to the finest mip both rooms afford
	/// (<see cref="FinestAffordable"/>), and what it's admitted takes its whole new image from <paramref name="videoGrow"/> and
	/// what that adds to the resident bytes from <paramref name="budgetGrow"/>, before the next is looked at. Admitted while
	/// fewer than <paramref name="buildsAtOnce"/> builds run (<paramref name="builds"/> already) and, past the first, the mips
	/// in flight (<paramref name="ahead"/>) are under <paramref name="aheadMost"/>. Returns how many could grow.
	/// </summary>
	internal static int AdmitGrowth( List<StreamedTexture> candidates, ref long videoGrow, ref long budgetGrow, int builds, int buildsAtOnce, ref long ahead, long aheadMost,
		List<(StreamedTexture Texture, int Top, long Bytes)> admitted )
	{
		var waiting = 0;
		foreach ( var texture in candidates )
		{
			// Its whole image is new memory until the swap; the budget is charged what it adds to the resident bytes
			var top = FinestAffordable( texture.MipBytes, texture.Reachable, texture.ResidentTop, texture.ResidentBytes, videoGrow, budgetGrow, out var bytes );
			if ( top < 0 ) continue;
			waiting++;
			var running = builds + admitted.Count;
			if ( running >= buildsAtOnce || (running > 0 && ahead >= aheadMost) ) continue;
			videoGrow -= bytes;
			budgetGrow -= bytes - texture.ResidentBytes;
			ahead += bytes;
			admitted.Add( (texture, top, bytes) );
		}

		return waiting;
	}

	/// <summary>
	/// The finest mip from <paramref name="top"/> a texture holding <paramref name="residentTop"/> on (<paramref name="residentBytes"/>)
	/// can grow to: its whole new image (<paramref name="bytes"/>) within <paramref name="videoGrow"/>, and what that adds to
	/// the resident bytes within <paramref name="budgetGrow"/>. Short of either for the finest, it's the finest both afford;
	/// -1 when none finer than what it holds does.
	/// </summary>
	internal static int FinestAffordable( long[] mipBytes, int top, int residentTop, long residentBytes, long videoGrow, long budgetGrow, out long bytes )
	{
		top = Math.Max( top, 0 );
		bytes = 0;
		for ( int mip = top; mip < mipBytes.Length; mip++ ) bytes += mipBytes[mip];
		while ( top < residentTop && (bytes > videoGrow || bytes - residentBytes > budgetGrow) ) bytes -= mipBytes[top++];
		return top < residentTop ? top : -1;
	}

	void StartBuild( StreamedTexture texture, int top, long bytes )
	{
		var build = new Build { Texture = texture, Top = top, Bytes = bytes, Content = device.Content, Gpu = device.Gpu, Uploads = device.Uploads, UndecodedFrom = CopyResidentMips && top < texture.ResidentTop ? texture.ResidentTop : int.MaxValue };
		BuildsStarted++;
		build.Read = BackendDevice.Read( Build.ReadFile, build );
		texture.Building = build;
		builds.Add( build );
	}

	/// <summary>
	/// A texture's mips from <paramref name="top"/>, reading only as much of its file as they need; null when it can't be
	/// read. Its file is read into, and its mips decoded into, <see cref="ContentBuffers"/>: <see cref="TextureFile.Release"/>
	/// it once they're written.
	/// </summary>
	internal static TextureFile ReadMips( ContentFiles content, string path, int top )
	{
		string source = null;
		return ReadMips( content, path, top, ref source );
	}

	/// <summary>
	/// As <see cref="ReadMips(ContentFiles, string, int)"/>, from the file <paramref name="source"/> names when it's still there,
	/// else where the path is found, which it's set to (<see cref="ContentFiles.TryReadPrefixPooled(string, long, ref string)"/>).
	/// The file read keeps it as its <see cref="TextureFile.Source"/>.
	/// </summary>
	internal static TextureFile ReadMips( ContentFiles content, string path, int top, ref string source ) => ReadMips( content, path, top, ref source, out _ );

	/// <summary>
	/// As <see cref="ReadMips(ContentFiles, string, int, ref string)"/>, with the length of the file it last read as it was
	/// opened (-1 for a package's, or none).
	/// </summary>
	internal static TextureFile ReadMips( ContentFiles content, string path, int top, ref string source, out long length ) => ReadMips( content, path, top, ref source, out length, int.MaxValue );

	/// <summary>
	/// As <see cref="ReadMips(ContentFiles, string, int, ref string, out long)"/>, leaving mips from
	/// <paramref name="undecodedFrom"/> on undecoded (<see cref="TextureFile.ReadPooledUndecodedFrom"/>).
	/// </summary>
	internal static TextureFile ReadMips( ContentFiles content, string path, int top, ref string source, out long length, int undecodedFrom )
	{
		length = -1;
		ContentBuffer data = default;
		try
		{
			// The header and the tail fit the first read of most textures; finer mips read the header, then on to them. Every
			// read is looked at before another, so the length given back is always that of a file whose bytes were looked at
			PrefixReadForTests?.Invoke( path, 0 );
			data = content.TryReadPrefixPooled( path, top < 0 ? TextureFile.TailBytes + 16384 : 16384, ref source, out length );
			for ( int i = 1; !data.IsNull; i++ )
			{
				var needed = TextureFile.PrefixNeeded( data.Span, top );
				if ( needed <= data.Length )
				{
					// The file's piece is the texture's now (its raw mips are read where they are in it)
					var file = data;
					data = default;
					var read = TextureFile.ReadPooledUndecodedFrom( file, top, undecodedFrom );
					if ( read is not null ) read.Source = source;
					return read;
				}

				// The whole file as it was opened (a loose file's; a package's length isn't known), and it doesn't hold them: it
				// can't give them, at that length
				if ( (length >= 0 && data.Length >= length) || i > 4 ) return null;

				ContentBuffers.Return( data );
				data = default;
				PrefixReadForTests?.Invoke( path, i );
				data = content.TryReadPrefixPooled( path, needed, ref source, out length );
			}

			return null;
		}
		catch ( InvalidDataException )
		{
			return null;
		}
		finally
		{
			ContentBuffers.Return( data );
		}
	}

	/// <summary>
	/// A texture's every mip, read and decoded into <see cref="ContentBuffers"/> as <see cref="ReadMips(ContentFiles, string, int)"/> reads them, or
	/// null when there's no file; throws for one that can't be read. <see cref="TextureFile.Release"/> it once written.
	/// <paramref name="decode"/> false leaves compressed mips in the file's piece for <see cref="TextureFile.Stage"/> to
	/// decode into its upload buffer (<see cref="TextureFile.ReadPooled"/>).
	/// </summary>
	internal static TextureFile ReadWhole( ContentFiles content, string path, bool decode = true )
	{
		var data = content.TryReadPrefixPooled( path, long.MaxValue );
		return data.IsNull ? null : TextureFile.ReadPooled( data, 0, decode );
	}
}
