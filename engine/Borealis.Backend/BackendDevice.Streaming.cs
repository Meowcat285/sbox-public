using Borealis.Source2.Materials;
using Borealis.Source2.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Backend;

/// <summary>
/// Models loaded without holding up the frame (<see cref="LoadModelAsync"/>): a model's file, its materials' files and their
/// textures are read and decoded on workers, then its buffers, materials and textures are made on the caller's thread, a
/// few each frame within <see cref="LoadBudgetMs"/>. <see cref="LoadModel"/> still loads at once, for what must be there
/// (the lab, tests, and anything that measures).
/// </summary>
public sealed partial class BackendDevice
{
	readonly ConcurrentDictionary<string, Task<ModelFile>> modelReads = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, (MaterialFile File, long ReadAt)> readMaterials = new( StringComparer.OrdinalIgnoreCase );

	// A texture read ahead and any image and upload buffer made for it on the worker, under loadedTextures' lock.
	readonly Dictionary<string, (TextureFile File, Borealis.Gpu.TextureHandle Image, Borealis.Gpu.BufferHandle Staged, long ReadAt)> readTextures = new( StringComparer.OrdinalIgnoreCase );

	long readAheadBytes;

	/// <summary>Bytes of the mips of textures read ahead that nothing has made yet, for stats.</summary>
	internal long ReadAheadBytes => Volatile.Read( ref readAheadBytes );

	/// <summary>The most <see cref="ReadAheadBytes"/> at once so far, for stats.</summary>
	internal long PeakReadAheadBytes { get; private set; }

	/// <summary>
	/// Bytes of mips textures read ahead may hold before the next read waits for them to be made (<see cref="ReadAheadWaitMs"/>):
	/// their arrays come from <see cref="Borealis.Source2.ContentBuffers"/>, and more than it keeps were made and let go again,
	/// a gigabyte of large-object garbage over Construct's load. 0 for no bound.
	/// </summary>
	public static long ReadAheadMaxBytes { get; set; } = 128L << 20;

	/// <summary>How long a texture's read waits for <see cref="ReadAheadMaxBytes"/> to have room at most, then reads anyway.</summary>
	public static int ReadAheadWaitMs { get; set; } = 250;

	// On a worker: what's read ahead is made by the frame's thread, so its reads may outrun it; wait a while for room, not
	// for ever, as what fills it may be waiting for a model this read is part of
	void WaitForReadAheadRoom()
	{
		var max = ReadAheadMaxBytes;
		if ( max <= 0 || ReadAheadBytes < max ) return;
		var start = Stopwatch.GetTimestamp();
		while ( ReadAheadBytes >= max && !workItems.IsClosed && Stopwatch.GetElapsedTime( start ).TotalMilliseconds < ReadAheadWaitMs ) Thread.Sleep( 1 );
	}

	// A texture read ahead joins readTextures (sign 1) or leaves it (-1), under loadedTextures' lock: its pooled mips (the image
	// and staging its worker made are held in the upload budget from before they're made until they're used or destroyed)
	void CountAhead( in (TextureFile File, Borealis.Gpu.TextureHandle Image, Borealis.Gpu.BufferHandle Staged, long ReadAt) ahead, int sign )
	{
		if ( ahead.File is not { } file ) return;
		var bytes = readAheadBytes + sign * file.HeldBytes;
		Volatile.Write( ref readAheadBytes, bytes );
		if ( bytes > PeakReadAheadBytes ) PeakReadAheadBytes = bytes;
	}

	/// <summary>
	/// Read-ahead data is kept through the build backlog, but not indefinitely if nothing loads its exact path: this many
	/// seconds. For tests.
	/// </summary>
	internal static double ReadAheadSeconds { get; set; } = 30;

	void FreeIdleReadAhead()
	{
		var due = Stopwatch.GetTimestamp() - (long)(ReadAheadSeconds * Stopwatch.Frequency);
		foreach ( var entry in readMaterials )
		{
			if ( entry.Value.ReadAt <= due ) readMaterials.TryRemove( entry );
		}

		lock ( loadedTextures )
		{
			foreach ( var (path, ahead) in readTextures )
			{
				if ( ahead.ReadAt > due ) continue;
				readTextures.Remove( path );
				CountAhead( ahead, -1 );
				ReleaseAhead( ahead );
			}
		}

		FreeUnmadeModelReads( due );
	}

	// Model reads no model was made from, by when they were first seen so, and the paths of the models made (reused)
	readonly Dictionary<string, long> unmadeReads = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> madePaths = new( StringComparer.OrdinalIgnoreCase );
	int madeCapacity;

	// Model reads begun and models made or freed, counted; the count the last look at the reads saw, and whether a read was
	// still going then. A look with nothing new to see is skipped: it walked every made model and every read each frame
	int modelReadChanges, modelReadsSeen = -1;
	bool modelReadsOpen;

	/// <summary>
	/// Let go of model reads nothing has made a model from for <see cref="ReadAheadSeconds"/>: a map left while its models were
	/// still being made (328 MiB of Construct's vertices and indices stayed at the menu for good), or a model read for its file
	/// alone (a trace's, an aggregate's draw calls). A made model's read goes when it's freed; these only went with the device.
	/// The next ask reads it again. On the frame's thread, as <see cref="LoadModelAsync"/>.
	/// </summary>
	void FreeUnmadeModelReads( long due )
	{
		if ( modelReads.IsEmpty && unmadeReads.Count == 0 ) return;

		// Unchanged since the last look: no read began or ended, no model was made or freed, and none waits its time out
		var changes = Volatile.Read( ref modelReadChanges );
		if ( unmadeReads.Count == 0 && !modelReadsOpen && changes == modelReadsSeen ) return;
		(modelReadsSeen, modelReadsOpen) = (changes, false);

		madePaths.Clear();
		foreach ( var key in streamedModels.Keys ) madePaths.Add( key.Path );

		var now = Stopwatch.GetTimestamp();
		foreach ( var (path, read) in modelReads )
		{
			if ( !read.IsCompleted )
			{
				modelReadsOpen = true;
				continue;
			}

			if ( madePaths.Contains( path ) ) continue;
			if ( !unmadeReads.TryGetValue( path, out var since ) ) unmadeReads[path] = now;
			else if ( since <= due ) modelReads.TryRemove( new KeyValuePair<string, Task<ModelFile>>( path, read ) );
		}

		// Forget those made since, or gone
		foreach ( var path in unmadeReads.Keys )
		{
			if ( madePaths.Contains( path ) || !modelReads.ContainsKey( path ) ) unmadeReads.Remove( path );
		}
	}

	/// <summary>
	/// A whole texture read ahead (<see cref="LoadTextureAsync"/>, a map's lightmaps, a model's texture that doesn't stream)
	/// of at least this many bytes has its image made on the worker too: the driver's allocation for one takes milliseconds,
	/// and a map's lightmaps took 100 ms of a frame. 0 makes none ahead. For comparisons.
	/// </summary>
	public static long ImageAheadBytes { get; set; } = 1 << 20;

	/// <summary>
	/// An image made ahead (<see cref="ImageAheadBytes"/>) whose top mip is at least this many bytes has its mips copied
	/// into an upload buffer of its own on the worker too, so the frame that makes it only records copies: written there, a
	/// mip larger than an upload page took an upload allocation of its own, about 20 ms each, and Construct's lightmaps took
	/// 96 ms of a frame after its load. 0 stages none. For comparisons.
	/// </summary>
	public static long StageAheadBytes { get; set; } = 4 << 20;
	readonly Dictionary<(string Path, ulong Groups), RenderMesh> streamedModels = new();
	int readsPending;
	ulong loadFrame, budgetFrame;
	long budgetEnd;

	/// <summary>
	/// Whether whoever asks for models here (the game window's mirror) loads them with <see cref="LoadModelAsync"/> rather
	/// than <see cref="LoadModel"/>.
	/// </summary>
	public bool AsyncModels { get; set; }

	/// <summary>
	/// Whether material textures stream (<see cref="TextureStreamer"/>): made from their tails, with the mips their draws
	/// ask for read and swapped in later, within video memory's room. Set before loading anything.
	/// </summary>
	public bool StreamTextures { get; set; }

	/// <summary>A budget in bytes for streamed textures, or 0 for as much as video memory has room for.</summary>
	public long TextureBudgetBytes
	{
		get => Streamer.BudgetBytes;
		set => Streamer.BudgetBytes = value;
	}

	/// <summary>
	/// The largest side a streamed texture's mips may have, or 0 for any: the texture quality's
	/// <c>r_texture_stream_max_resolution</c>. Textures that hold finer mips give them back.
	/// </summary>
	public int TextureMaxSide
	{
		get => Streamer.MaxSide;
		set => Streamer.MaxSide = value;
	}

	TextureStreamer streamer;

	/// <summary>Textures of this device disposed so far (<see cref="BackendTexture.Dispose"/>, any thread): the streamer looks for disposed ones when it moves.</summary>
	internal int TexturesDisposed;

	// Made once whichever thread asks first: the engine's texture loads keep their images with it from workers too
	internal TextureStreamer Streamer => Volatile.Read( ref streamer ) ?? MakeStreamer();

	TextureStreamer MakeStreamer()
	{
		Interlocked.CompareExchange( ref streamer, new TextureStreamer( this ) { Loading = loading, CopyResidentMips = !HasSwitch( "-borealisgpu-nomipcopy" ) }, null );
		return streamer;
	}

	internal override bool StreamsTextures => StreamTextures;

	internal override void AddTextureSizes( ITextureSizeSource source )
	{
		if ( StreamTextures ) Streamer.AddSource( source );
	}

	internal override void RemoveTextureSizes( ITextureSizeSource source ) => streamer?.RemoveSource( source );

	/// <summary>
	/// Whether streamed textures still want mips they don't hold and have room for, or have builds in flight. What
	/// measures or compares frames waits until it's false, as for <see cref="LoadingModels"/>.
	/// </summary>
	public bool StreamingTextures => streamer is { } s && s.Waiting > 0;

	/// <summary>Streamed textures, for the window's stats: how many, their bytes now and at the mips they want, builds in flight.</summary>
	public string DescribeStreaming() => streamer is not { } s ? null
		: $"streamed textures {s.Count}, {s.ResidentBytes >> 20} MiB resident, {s.WantedBytes >> 20} MiB wanted, {s.BuildsInFlight} building, {s.GivenBack} given back";

	/// <summary>Streamed textures' bytes now and at the mips they want, and builds in flight; null when nothing streams.</summary>
	public (long Resident, long Wanted, int Building)? StreamingStats => streamer is { } s ? (s.ResidentBytes, s.WantedBytes, s.BuildsInFlight) : null;

	/// <summary>
	/// An ask for <paramref name="size"/> texels of one texture (the engine's <c>Texture.MarkUsed</c>), as a draw of its
	/// material asks; nothing for a texture that doesn't stream. Any thread.
	/// </summary>
	internal void AskTexture( GpuTexture texture, int size )
	{
		if ( streamer is not { } s || texture is not BackendTexture { Stream: { } stream } ) return;
		stream.Asks.Ask( s, size );
	}

	/// <summary>A draw's texture size (<c>TextureSizes</c>) for its material's streamed textures, from any recording thread.</summary>
	internal void AskTextures( GpuMaterial material, int size )
	{
		if ( streamer is not { } s ) return;
		switch ( material )
		{
			case BackendMaterial m: m.Asks.Ask( s, size ); break;
			case SurfaceMaterial m: m.Asks.Ask( s, size ); break;
		}
	}

	/// <summary>
	/// Main thread time each frame may spend making models whose files have been read (<see cref="LoadModelAsync"/>), at
	/// least: while frames are slower (a map loading), up to <see cref="LoadBudgetShare"/> of the last one.
	/// </summary>
	public double LoadBudgetMs { get; set; } = 6;

	/// <summary>
	/// The share of the last frame's time the next may spend making models, up to <see cref="LoadBudgetMaxMs"/>, when that's
	/// more than <see cref="LoadBudgetMs"/>; the upload budget grows with it. A map's models arrive while its first frames are
	/// slow anyway, and a fast frame's budget would spread them over many seconds.
	/// </summary>
	public double LoadBudgetShare { get; set; } = 0.25;

	/// <summary>The most main thread time a frame spends making models, however slow the last one was.</summary>
	public double LoadBudgetMaxMs { get; set; } = 32;

	long lastFrameStart, lastFrameTicks;

	/// <summary>
	/// Bytes of buffers and textures each frame may upload for what <see cref="LoadModelAsync"/> and
	/// <see cref="LoadTextureAsync"/> make, so the GPU isn't held up copying a whole map in one frame.
	/// </summary>
	public long LoadUploadBytes { get; set; } = 32 << 20;

	/// <summary>
	/// Whether a loading screen hides the frames (the host says so each frame): nobody watches them, so what's read is made
	/// within <see cref="LoadingBudgetMs"/> and <see cref="LoadingUploadBytes"/> a frame instead, and textures stream faster
	/// (<see cref="TextureStreamer.Loading"/>). A map's models are then made before its first frame, as native makes them in
	/// its load, rather than over the seconds after it. As a load starts, its meshes start new geometry pages
	/// (<see cref="GpuDrivenTables.StartNewPages"/>), so they go with it, and the compute pipelines its first frames make
	/// whatever the map are queued (<see cref="QueueLoadPipelines"/>). Optimised links wait for it to end
	/// (<see cref="Borealis.Gpu.Device.HoldOptimisedLinks"/>): the fast links draw the same meanwhile.
	/// </summary>
	public bool Loading
	{
		get => loading;
		set
		{
			// A load starts when it was off for more than the frame start between the host's two calls (the frame's start says no
			// load is showing, then a scene not shown yet is loaded ahead): set each frame that way, every frame started new
			// pages and queued the load's pipelines again, for the whole of a map added without a loading screen
			if ( value && !loading && (loadingEndedFrame is not { } ended || loadFrame > ended + 1) )
			{
				gpuDrivenTables?.StartNewPages();
				QueueLoadPipelines();
			}

			if ( !value && loading ) loadingEndedFrame = loadFrame;
			loading = value;
			if ( streamer is { } textures ) textures.Loading = value;
			Gpu.HoldRelocation = value;
			Gpu.BuildersYield = !value;
			Gpu.HoldOptimisedLinks = value;
			Sandbox.ShaderCompiler.Slang.SlangWorkers.Yield = !value;
		}
	}

	bool loading;

	// The frame (loadFrame) the last load ended in, if one has
	ulong? loadingEndedFrame;

	/// <summary>Main thread time a frame behind a loading screen may spend making models (<see cref="Loading"/>).</summary>
	public double LoadingBudgetMs { get; set; } = 100;

	/// <summary>Bytes a frame behind a loading screen may upload for what's made (<see cref="Loading"/>).</summary>
	public long LoadingUploadBytes { get; set; } = 256 << 20;

	/// <summary>Models still being read on workers for <see cref="LoadModelAsync"/>.</summary>
	public int ModelReadsPending => Volatile.Read( ref readsPending );

	/// <summary>
	/// Whether models are still loading: being read, or asked for in the last two frames and not made yet. What measures or
	/// compares frames waits until it's false.
	/// </summary>
	public bool LoadingModels => ModelReadsPending > 0 || pendingFrame + 2 > loadFrame;

	/// <summary>
	/// Whether shaders and pipelines the frames asked for are still being made on workers: pass module stages, surfaces,
	/// pipelines whose draws are skipped until they're ready, and those a load queues ahead (<see cref="QueueLoadPipelines"/>).
	/// A load waits behind its loading screen until it's false, as for <see cref="LoadingModels"/>, so the first frame it
	/// shows compiles nothing.
	/// </summary>
	public bool CompilingShaders => CompilingStages || Gpu.DeferredPipelines.Pending > 0;

	/// <summary>
	/// <see cref="CompilingShaders"/> but for pipelines whose draws are skipped meanwhile: shader stages and surfaces being
	/// compiled, and the compute pipelines a load queued ahead (<see cref="QueueLoadPipelines"/>).
	/// </summary>
	public bool CompilingStages => Passes.Compiling > 0 || (surfaces?.Compiling ?? 0) > 0 || LoadPipelinesPending;

	/// <summary>The time between the last two frames' starts, for the load budget.</summary>
	void TimeFrame()
	{
		var now = Stopwatch.GetTimestamp();
		lastFrameTicks = lastFrameStart == 0 ? 0 : now - lastFrameStart;
		lastFrameStart = now;
	}

	ulong pendingFrame;

	/// <summary>
	/// Where content reads run (models, their materials and textures, streamed mips): the thread pool, at most a core's worth
	/// at once. Started one task each, a map's thousands of reads grew the pool to hundreds of threads that slowed each other
	/// and the main thread.
	/// </summary>
	internal static TaskScheduler Reads { get; } = new ConcurrentExclusiveSchedulerPair( TaskScheduler.Default, Math.Max( Environment.ProcessorCount - 2, 2 ) ).ConcurrentScheduler;

	/// <summary>Run a content read on <see cref="Reads"/>.</summary>
	internal static Task<T> Read<T>( Func<T> read ) => Task.Factory.StartNew( read, CancellationToken.None, TaskCreationOptions.DenyChildAttach, Reads );

	/// <summary>Run a content read on <see cref="Reads"/>, with its state passed rather than captured.</summary>
	internal static Task<T> Read<T>( Func<object, T> read, object state ) => Task.Factory.StartNew( read, state, CancellationToken.None, TaskCreationOptions.DenyChildAttach, Reads );

	/// <summary>
	/// A model as <see cref="LoadModel"/> makes it (every mesh group in <paramref name="meshGroups"/>, the default material
	/// group), without waiting: while its files are read on a worker, or once this frame's <see cref="LoadBudgetMs"/> is
	/// spent, it's null with <paramref name="pending"/> set; ask again later. Null without pending when there's no compiled
	/// model. Call on one thread at a time.
	/// </summary>
	/// <remarks>
	/// Without <paramref name="pin"/> the caller holds the model it gets (<see cref="HoldModel"/>) and it's freed once nothing
	/// holds it (<see cref="ReleaseModel"/>), as a world's mirror does. A model loaded pinned once stays.
	/// </remarks>
	public RenderMesh LoadModelAsync( string path, ulong meshGroups, out bool pending, bool pin = true )
	{
		pending = false;
		if ( string.IsNullOrEmpty( path ) ) return null;
		if ( streamedModels.TryGetValue( (path, meshGroups), out var made ) )
		{
			if ( pin && made is not null ) PinModel( made );
			return made;
		}

		// A model whose file wasn't there is looked for again once the content changes or its wait is over
		if ( missingModels.Count > 0 && missingModels.TryGetValue( path, out var missing ) && missing.Content == Content.Version && Stopwatch.GetTimestamp() < missing.RetryAt )
			return null;

		var read = ReadModel( path );
		if ( !read.IsCompleted )
		{
			pending = true;
			pendingFrame = loadFrame;
			return null;
		}

		if ( !read.IsCompletedSuccessfully || read.Result is not { } file )
		{
			Missing( path, read );
			return null;
		}

		if ( missingModels.Count > 0 ) missingModels.Remove( path );

		if ( !WithinBudget() )
		{
			pending = true;
			pendingFrame = loadFrame;
			return null;
		}

		// Its buffers and textures written with the frame's next submission, not each waited for
		// What it uploads is the models' share's (every write here is deferred, so counted as they are)
		var started = Stopwatch.GetTimestamp();
		var deferred = Gpu.DeferredUploadBytes;
		using ( Zones.ModelMake.Start() )
		using ( Gpu.DeferUploads() )
			made = BackendModel.Create( this, file, meshGroups );
		Uploads.Charge( UploadUse.Models, Gpu.DeferredUploadBytes - deferred );
		SlowModelMake( path, started );
		streamedModels[(path, meshGroups)] = made;

		// The made paths' set (FreeUnmadeModelReads) grows with the models, doubling, as a load makes them: grown in its first sweep
		// after the load, it was a set the size of the map's models made in the frame the loading screen went
		if ( streamedModels.Count > madeCapacity ) madeCapacity = madePaths.EnsureCapacity( streamedModels.Count * 2 );
		Interlocked.Increment( ref modelReadChanges );
		if ( made is not null )
		{
			lock ( modelLives ) modelLives[made] = new ModelLife { Key = (path, meshGroups), Mesh = made, Model = made.Geometry as BackendModel, Pinned = pin };
		}

		return made;
	}

	// Each resource's revision what was made of its file was last forgotten at (LoadModelAsync with a source), by the resource
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, System.Runtime.CompilerServices.StrongBox<int>> forgottenAt = new();

	/// <summary>
	/// <see cref="LoadModelAsync"/> for a resource (<paramref name="source"/>) at
	/// <paramref name="revision"/>, how many times it has reloaded: the first ask at a revision it hasn't been asked at before
	/// forgets what was made of its file (<paramref name="sourcePath"/>, <see cref="InvalidateModel"/>) once, whoever asks
	/// (a world's mirror, a direct draw), so every one of them gets the model as the file is now.
	/// </summary>
	internal RenderMesh LoadModelAsyncAt( string path, ulong meshGroups, out bool pending, bool pin, object source, int revision, string sourcePath )
	{
		if ( source is not null && revision != 0 )
		{
			var seen = forgottenAt.GetValue( source, static _ => new() );
			if ( seen.Value != revision )
			{
				seen.Value = revision;
				InvalidateModel( sourcePath ?? path );
			}
		}

		return LoadModelAsync( path, meshGroups, out pending, pin );
	}

	/// <summary>
	/// Seconds before a model whose file wasn't there is read again, unless the content changes first: doubled each time it
	/// still isn't, up to <see cref="MissingModelMostSeconds"/>, so one that never comes costs a read now and then.
	/// </summary>
	internal static double MissingModelSeconds { get; set; } = 1;

	/// <summary>The longest wait between reads of a model whose file still isn't there (<see cref="MissingModelSeconds"/>).</summary>
	internal static double MissingModelMostSeconds { get; set; } = 60;

	// Models whose files weren't there when read, by path: the content's version then, when to read again, and the wait after
	readonly Dictionary<string, ((int, long) Content, long RetryAt, double Wait, long Miss)> missingModels = new( StringComparer.OrdinalIgnoreCase );

	// Misses noted so far: each one's number (MissOf)
	long misses;

	/// <summary>
	/// Note a model read that found no file. Its read goes, so the next ask after the wait (or a content change) reads again:
	/// kept, it stayed missing until something reloaded it.
	/// </summary>
	void Missing( string path, Task<ModelFile> read )
	{
		modelReads.TryRemove( new KeyValuePair<string, Task<ModelFile>>( path, read ) );
		var wait = missingModels.TryGetValue( path, out var before ) ? Math.Min( before.Wait * 2, MissingModelMostSeconds ) : MissingModelSeconds;

		// The content as it was when the read began: one mounted while it read, before this, is a change it hasn't seen
		var content = read.AsyncState is System.Runtime.CompilerServices.StrongBox<(int, long)> began ? began.Value : Content.Version;
		missingModels[path] = (content, Stopwatch.GetTimestamp() + (long)(wait * Stopwatch.Frequency), wait, ++misses);
	}

	/// <summary>
	/// The number of the miss a model's file is under now (<see cref="ModelMissing"/>), or 0 when it isn't missing: what
	/// cached a missing model's absence keeps it, to see the miss end (<see cref="MissOver"/>) whoever's read ended it.
	/// </summary>
	internal long MissOf( string path ) => missingModels.Count > 0 && !string.IsNullOrEmpty( path ) && missingModels.TryGetValue( path, out var missing ) ? missing.Miss : 0;

	/// <summary>
	/// Whether the miss <paramref name="miss"/> (<see cref="MissOf"/>) of a model's file has ended or is due to be read again:
	/// another asker read the file since (made, or missing again under another miss), or the content changed, or its wait
	/// is over. False for no miss (0).
	/// </summary>
	internal bool MissOver( string path, long miss ) => miss != 0 && (MissOf( path ) != miss || MissingModelDue( path ));

	/// <summary>Whether a model's file wasn't there when last read (<see cref="LoadModelAsync"/> said so without pending).</summary>
	internal bool ModelMissing( string path ) => missingModels.Count > 0 && !string.IsNullOrEmpty( path ) && missingModels.ContainsKey( path );

	/// <summary>
	/// Whether a model whose file wasn't there is to be read again now (the content changed, or its wait is over): what
	/// waits for it asks again. On the frame's thread, as <see cref="LoadModelAsync"/>.
	/// </summary>
	internal bool MissingModelDue( string path )
		=> missingModels.Count > 0 && !string.IsNullOrEmpty( path ) && missingModels.TryGetValue( path, out var missing ) && (missing.Content != Content.Version || Stopwatch.GetTimestamp() >= missing.RetryAt);


	/// <summary>
	/// A model's file changed (a reload): forget what was made of it and its read, so the next ask reads and makes it again.
	/// Every mesh group set of it goes. What was made of it before is freed once nothing holds it, as a model let go is
	/// (<see cref="ModelGraceSeconds"/>, kept while drawn), pinned or not: no ask returns it again.
	/// </summary>
	internal void InvalidateModel( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return;
		modelReads.TryRemove( path, out _ );
		unmadeReads.Remove( path );
		missingModels.Remove( path );
		Interlocked.Increment( ref modelReadChanges );

		invalidated.Clear();
		foreach ( var (key, _) in streamedModels )
		{
			if ( string.Equals( key.Path, path, StringComparison.OrdinalIgnoreCase ) ) invalidated.Add( key );
		}

		if ( invalidated.Count == 0 ) return;
		lock ( modelLives )
		{
			foreach ( var key in invalidated )
			{
				if ( !streamedModels.Remove( key, out var mesh ) || mesh is null || !modelLives.TryGetValue( mesh, out var life ) ) continue;
				life.Key = default;
				life.Pinned = false;
				if ( life.Holders == 0 ) QueueUnheld( life );
			}
		}

		invalidated.Clear();
	}

	readonly List<(string Path, ulong Groups)> invalidated = new();

	//
	// Model lifetimes: a model loaded for worlds' mirrors is held by each (HoldModel) and freed a while after the last lets
	// go (ReleaseModel), its vertices and indices given back to the GPU-driven pages
	//

	sealed class ModelLife
	{
		public (string Path, ulong Groups) Key;

		public RenderMesh Mesh;

		/// <summary>Its geometry, whose last use (<see cref="BackendModel.LastUsedFrame"/>) says whether anything still draws it.</summary>
		public BackendModel Model;
		public int Holders;
		public bool Pinned;
		public long ReleasedAt;

		/// <summary>The device frame the last holder let it go in.</summary>
		public long ReleasedFrame;

		/// <summary>Whether it has been reported as drawn after its last holder let it go.</summary>
		public bool Reported;

		/// <summary>Whether it's in the unheld models, once however often it was held and let go again.</summary>
		public bool Queued;
	}

	readonly Dictionary<RenderMesh, ModelLife> modelLives = new( ReferenceEqualityComparer.Instance );
	readonly List<ModelLife> unheldModels = new();
	readonly List<RenderMesh> freeing = new();
	HashSet<string> freedPaths;
	List<string> warnings;

	/// <summary>Seconds a model nothing holds is kept, so the same map loaded again soon finds it.</summary>
	public static double ModelGraceSeconds { get; set; } = 10;

	/// <summary>Models freed after nothing held them, for soaks and tests.</summary>
	public int ModelsFreed { get; private set; }

	/// <summary>A world draws <paramref name="mesh"/> (loaded unpinned by <see cref="LoadModelAsync"/>).</summary>
	public void HoldModel( RenderMesh mesh )
	{
		if ( mesh is null ) return;
		lock ( modelLives )
		{
			if ( modelLives.TryGetValue( mesh, out var life ) ) life.Holders++;
		}
	}

	/// <summary>A world that held <paramref name="mesh"/> no longer draws it: the last one lets it go after <see cref="ModelGraceSeconds"/>.</summary>
	public void ReleaseModel( RenderMesh mesh )
	{
		if ( mesh is null ) return;
		lock ( modelLives )
		{
			if ( !modelLives.TryGetValue( mesh, out var life ) || life.Holders == 0 ) return;
			if ( --life.Holders > 0 || life.Pinned ) return;
			QueueUnheld( life );
		}
	}

	void QueueUnheld( ModelLife life )
	{
		life.ReleasedAt = Stopwatch.GetTimestamp();
		life.ReleasedFrame = (long)Gpu.FrameNumber;
		if ( life.Queued ) return;
		life.Queued = true;
		unheldModels.Add( life );
	}

	/// <summary>
	/// A model made at run time (<see cref="MakeModel"/>, no file behind it) is held by worlds as a loaded one is
	/// (<see cref="HoldModel"/>) and freed <see cref="ModelGraceSeconds"/> after the last lets go: a game's procedural model
	/// still referenced after its map was unloaded held a vertex page and a 56 MiB index page. Its maker makes it again if
	/// it's asked for after that (<see cref="BackendModel.Freed"/>).
	/// </summary>
	public void TrackModel( RenderMesh mesh )
	{
		if ( mesh is null ) return;
		lock ( modelLives ) modelLives.TryAdd( mesh, new ModelLife { Mesh = mesh, Model = mesh.Geometry as BackendModel } );
	}

	void PinModel( RenderMesh mesh )
	{
		lock ( modelLives )
		{
			if ( modelLives.TryGetValue( mesh, out var life ) ) life.Pinned = true;
		}
	}

	/// <summary>Models kept because something drew them after their last holder let go, for soaks and tests.</summary>
	public int ModelsDrawnUnheld { get; private set; }

	/// <summary>
	/// At a frame's start: free the models nothing has held for <see cref="ModelGraceSeconds"/> (the next ask loads them
	/// again), and the GPU-driven pages all of whose meshes have gone. One something drew after its last holder let go is
	/// kept, for another grace period from then, and reported once: freeing it would leave that draw binding destroyed buffers.
	/// </summary>
	void FreeUnheldModels()
	{
		if ( unheldModels.Count > 0 )
		{
			var due = Stopwatch.GetTimestamp() - (long)(ModelGraceSeconds * Stopwatch.Frequency);
			lock ( modelLives )
			{
				for ( int i = unheldModels.Count - 1; i >= 0; i-- )
				{
					var life = unheldModels[i];
					if ( life.Holders > 0 || life.Pinned )
					{
						life.Queued = false;
						unheldModels.RemoveAt( i );
						continue;
					}

					if ( life.ReleasedAt > due ) continue;
					if ( life.Model is { } drawn && drawn.LastUsedFrame > life.ReleasedFrame )
					{
						life.ReleasedAt = Stopwatch.GetTimestamp();
						life.ReleasedFrame = (long)Gpu.FrameNumber;
						ModelsDrawnUnheld++;
						if ( !life.Reported ) (warnings ??= new()).Add( drawn.Name );
						life.Reported = true;
						continue;
					}

					life.Queued = false;
					unheldModels.RemoveAt( i );
					modelLives.Remove( life.Mesh );
					freeing.Add( life.Mesh );
					if ( life.Key.Path is not null )
					{
						streamedModels.Remove( life.Key );
						Interlocked.Increment( ref modelReadChanges );
						(freedPaths ??= new( StringComparer.OrdinalIgnoreCase )).Add( life.Key.Path );
					}
				}
			}

			// A freed model's file (its vertices and indices as read) goes too, unless another of its mesh group sets is still made
			if ( freedPaths is { Count: > 0 } )
			{
				foreach ( var key in streamedModels.Keys ) freedPaths.Remove( key.Path );
				foreach ( var path in freedPaths ) modelReads.TryRemove( path, out _ );
				freedPaths.Clear();
			}

			if ( warnings is not null )
			{
				foreach ( var name in warnings ) Warn?.Invoke( $"Borealis.Gpu: {name} is still drawn after the last world holding it let it go; kept until nothing draws it" );
				warnings.Clear();
			}

			foreach ( var mesh in freeing )
			{
				(mesh.Geometry as BackendModel)?.Free();
				ModelsFreed++;
			}

			// What the models' textures shared memory blocks with is moved out of those left mostly empty
			if ( freeing.Count > 0 && streamer is { } textures ) textures.CompactSoon();
			freeing.Clear();
		}

		lock ( freedMaterials )
		{
			if ( Volatile.Read( ref releasedMaterials ) is { } releases )
			{
				while ( releases.TryDequeue( out var released ) ) freedMaterials.Add( released );
			}

			// Ones let go of that a draw kept from before drew again since (records and objects made for them again): kept while
			// such draws use them, so a record is reused rather than appended again every frame, and retired once they stop
			gpuDrivenTables?.TakeRemade( remadeNow );
			materialCache?.TakeRemade( remadeNow );
			foreach ( var material in remadeNow ) lingering.TryAdd( material, 0 );
			remadeNow.Clear();
			if ( lingering.Count > 0 )
			{
				foreach ( var (material, undrawn) in lingering )
				{
					if ( material.TakeDrawn() ) lingerCounts.Add( (material, 0) );
					else if ( undrawn + 1 > LingerFrames ) lingerDone.Add( material );
					else lingerCounts.Add( (material, undrawn + 1) );
				}

				foreach ( var (material, undrawn) in lingerCounts ) lingering[material] = undrawn;
				foreach ( var material in lingerDone )
				{
					lingering.Remove( material );
					freedMaterials.Add( material );
				}

				lingerCounts.Clear();
				lingerDone.Clear();
			}

			if ( freedMaterials.Count > 0 )
			{
				// A surface's fallback is what the engine's draws take for it: its records go with it
				foreach ( var material in freedMaterials )
				{
					if ( material is SurfaceMaterial { Fallback: { } fallback } ) freedFallbacks.Add( fallback );
				}

				freedMaterials.UnionWith( freedFallbacks );
				freedFallbacks.Clear();

				// Records first, then the objects, which are retired until the frames still on the GPU are done with them
				foreach ( var material in freedMaterials ) material.LetGo = true;
				gpuDrivenTables?.ForgetMaterials( freedMaterials );
				surfaces?.Records.Forget( freedMaterials );

				// Their material objects and sets go, in one pass over the material cache, which hold them and their textures
				// otherwise; one still drawn makes them again. A surface keeps its fallback: a draw kept from before draws with it
				materialCache?.Invalidate( freedMaterials );
				RetiredMaterials?.AddRange( freedMaterials );
				freedMaterials.Clear();
			}
		}

		gpuDrivenTables?.FreeEmptyPages();
		Borealis.Source2.ContentBuffers.TrimIdle();
		Scratch.TrimIdle();
	}

	/// <summary>
	/// Read a procedural model's compiled bytes on a worker. The same reader can restore geometry after upload
	/// and must not hold the model alive; it returns null once the model is gone.
	/// </summary>
	public Task<ModelFile> ReadModelAsync( Func<byte[]> save )
		=> ReadModelAsync<object>( read => save() is { } bytes ? ModelFile.Read( bytes, read, save ) : null, null, null );

	/// <summary>
	/// Read a procedural model on a worker. The material predicate checks captured draw state without accessing native
	/// objects or creating materials on the worker.
	/// </summary>
	internal Task<ModelFile> ReadModelAsync<T>( Func<Func<string, byte[]>, ModelFile> read, T state, Func<T, int, int, bool> hasRuntimeMaterial )
	{
		Interlocked.Increment( ref readsPending );
		QueueWorkItem();
		return Read( () =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return null;
				using var zone = Zones.ModelRead.Start();
				return read( Content.TryRead ) is { } file ? ReadModelAhead( file, state, hasRuntimeMaterial ) : null;
			}
			finally
			{
				Interlocked.Decrement( ref readsPending );
				EndWorkItem( admitted );
			}
		} );
	}

	/// <summary>
	/// A model <see cref="ReadModelAsync"/> read, made as <see cref="LoadModelAsync"/> makes one: null with
	/// <paramref name="pending"/> set while it's read or once this frame's budget is spent; ask again later. Null without
	/// pending when it couldn't be read. Call on one thread at a time.
	/// </summary>
	public RenderMesh MakeModel( Task<ModelFile> read, ulong meshGroups, bool drawFastPath, out bool pending, bool generateLevels = true )
		=> MakeModel( read, (meshGroups, drawFastPath, generateLevels), static ( device, file, options ) =>
			BackendModel.Create( device, file, options.meshGroups, drawFastPath: options.drawFastPath, generateLevels: options.generateLevels ), out pending );

	internal RenderMesh MakeModel<T>( Task<ModelFile> read, T state, Func<BackendDevice, ModelFile, T, RenderMesh> make, out bool pending )
	{
		pending = false;
		if ( !read.IsCompleted || !WithinBudget() )
		{
			pending = true;
			pendingFrame = loadFrame;
			return null;
		}

		if ( !read.IsCompletedSuccessfully || read.Result is not { } file ) return null;
		var started = Stopwatch.GetTimestamp();
		var deferred = Gpu.DeferredUploadBytes;
		try
		{
			using ( Zones.ModelMake.Start() )
			using ( Gpu.DeferUploads() )
				return make( this, file, state );
		}
		finally
		{
			Uploads.Charge( UploadUse.Models, Gpu.DeferredUploadBytes - deferred );
			SlowModelMake( file.Name, started );
		}
	}

	/// <summary>A model taking longer than this to make (on the thread that asked) is logged.</summary>
	internal const double SlowModelMakeMs = 50;

	/// <summary>
	/// Logs (<see cref="GpuDevice.Warn"/>) a model made since <paramref name="started"/> that took over <see cref="SlowModelMakeMs"/>,
	/// with where it was asked for: what a long frame's <c>Borealis Model Make</c> zone waited on (a shader's module, its
	/// materials) is in the stack.
	/// </summary>
	void SlowModelMake( string name, long started )
	{
		var ms = Stopwatch.GetElapsedTime( started ).TotalMilliseconds;
		if ( ms > SlowModelMakeMs ) Warn?.Invoke( $"Borealis.Gpu: making model {name} took {ms:F1} ms on {System.Threading.Thread.CurrentThread.Name ?? "a thread"}: at {new StackTrace( 2, false )}" );
	}

	/// <summary>
	/// Whether this frame's <see cref="LoadBudgetMs"/> and <see cref="LoadUploadBytes"/> have room left; they start with the
	/// first thing made in the frame.
	/// </summary>
	bool WithinBudget()
	{
		var now = Stopwatch.GetTimestamp();
		if ( budgetFrame != loadFrame )
		{
			budgetFrame = loadFrame;
			var scale = LoadScale();
			budgetEnd = now + (long)((loading ? LoadingBudgetMs : LoadBudgetMs * scale) * Stopwatch.Frequency / 1000);
			Uploads.SetShare( UploadUse.Models, loading ? LoadingUploadBytes : (long)(LoadUploadBytes * scale) );
		}

		return now <= budgetEnd && Uploads.HasRoom( UploadUse.Models );
	}

	// How much more than LoadBudgetMs (and LoadUploadBytes) the next frame may spend making models: the share of the last
	// frame's time, up to LoadBudgetMaxMs
	double LoadScale() => Math.Clamp( LoadBudgetShare * lastFrameTicks * 1000.0 / Stopwatch.Frequency / LoadBudgetMs, 1.0, Math.Max( LoadBudgetMaxMs / LoadBudgetMs, 1.0 ) );

	/// <summary>
	/// The upload budget every kind of content this device makes as it arrives shares (<see cref="UploadBudget"/>): models
	/// (within <see cref="LoadUploadBytes"/> a frame, <see cref="LoadingUploadBytes"/> behind a loading screen), meshlets, LODs
	/// and streamed textures.
	/// </summary>
	public UploadBudget Uploads { get; }


	readonly ConcurrentDictionary<string, Task> textureReads = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A texture as <see cref="LoadTexture"/> makes it, without waiting: read and decoded on a worker, then made within
	/// <see cref="LoadBudgetMs"/>; null with <paramref name="pending"/> set until then. Call on one thread at a time. With
	/// <paramref name="hold"/> the texture it returns is held by the caller until <see cref="ReleaseTexture"/> (as
	/// <see cref="HoldTexture"/> holds one), not pinned.
	/// </summary>
	public GpuTexture LoadTextureAsync( string path, out bool pending, bool hold = false )
	{
		pending = false;
		if ( string.IsNullOrEmpty( path ) ) return null;
		lock ( loadedTextures )
		{
			if ( loadedTextures.ContainsKey( path ) ) return LoadOnce( path, streamed: false, hold );
		}

		var read = textureReads.GetOrAdd( path, static ( path, device ) => device.StartTextureRead( path ), this );
		if ( !read.IsCompleted || !WithinBudget() )
		{
			pending = true;
			pendingFrame = loadFrame;
			return null;
		}

		textureReads.TryRemove( path, out _ );
		var deferred = Gpu.DeferredUploadBytes;
		try
		{
			using ( Gpu.DeferUploads() )
				return LoadOnce( path, streamed: false, hold );
		}
		finally
		{
			Uploads.Charge( UploadUse.Models, Gpu.DeferredUploadBytes - deferred );
		}
	}

	Task StartTextureRead( string path )
	{
		Interlocked.Increment( ref readsPending );
		QueueWorkItem();
		return Read( () =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return false;
				ReadTextureAhead( path );
				return true;
			}
			finally
			{
				Interlocked.Decrement( ref readsPending );
				EndWorkItem( admitted );
			}
		} );
	}

	readonly ConcurrentDictionary<string, Task> materialReads = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A material as <see cref="ModelMaterial"/> holds it, without waiting: its file and textures read and decoded on a worker
	/// (as a model's materials are), then held and made; null with <paramref name="pending"/> set until they're read, and
	/// held only once it's returned. A world's sky asked for again after it was let go read its 64 MiB cube on the main
	/// thread (~300 ms in the next map's first frames).
	/// </summary>
	public GpuMaterial ModelMaterialAsync( string path, out bool pending )
	{
		pending = false;
		if ( string.IsNullOrEmpty( path ) ) return ModelMaterial( path );
		lock ( sharedMaterials )
		{
			if ( sharedMaterials.ContainsKey( path ) ) return ModelMaterial( path );
		}

		// Read, it's made within the frame's budget as a model is: with the models' share spent it waits for the next frame
		var read = materialReads.GetOrAdd( path, static ( path, device ) => device.StartMaterialRead( path ), this );
		if ( !read.IsCompleted || !WithinBudget() )
		{
			pending = true;
			pendingFrame = loadFrame;
			return null;
		}

		materialReads.TryRemove( path, out _ );
		// What its textures upload counts in the models' share of the frame, as a model's does
		var deferred = Gpu.DeferredUploadBytes;
		try
		{
			using ( Gpu.DeferUploads() )
				return ModelMaterial( path );
		}
		finally
		{
			Uploads.Charge( UploadUse.Models, Gpu.DeferredUploadBytes - deferred );
		}
	}

	/// <summary>
	/// Whether the material at <paramref name="path"/> is made or its file and textures have been read (as
	/// <see cref="ModelMaterialAsync"/> reads them), so making it now reads nothing on the calling thread; if neither, starts
	/// the read. Holds nothing.
	/// </summary>
	public bool MaterialRead( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return true;
		lock ( sharedMaterials )
		{
			if ( sharedMaterials.ContainsKey( path ) ) return true;
		}

		var read = materialReads.GetOrAdd( path, static ( path, device ) => device.StartMaterialRead( path ), this );
		if ( !read.IsCompleted )
		{
			pendingFrame = loadFrame;
			return false;
		}

		materialReads.TryRemove( path, out _ );
		return true;
	}

	/// <summary>Whether no read of a material's files started by <see cref="MaterialRead"/> is still going.</summary>
	public bool MaterialReadDone( string path ) => !materialReads.TryGetValue( path, out var read ) || read.IsCompleted;

	Task StartMaterialRead( string path )
	{
		Interlocked.Increment( ref readsPending );
		QueueWorkItem();
		return Read( () =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return false;
				ReadMaterialAhead( path );
				return true;
			}
			finally
			{
				Interlocked.Decrement( ref readsPending );
				EndWorkItem( admitted );
			}
		} );
	}

	/// <summary>Whether a texture has been read for <see cref="LoadTextureAsync"/> (or isn't being), so asking again can make it.</summary>
	public bool TextureRead( string path ) => !textureReads.TryGetValue( path, out var read ) || read.IsCompleted;

	/// <summary>Whether a model's files have been read for <see cref="LoadModelAsync"/>, so asking again can make it.</summary>
	public bool ModelRead( string path ) => modelReads.TryGetValue( path, out var read ) && read.IsCompleted;

	/// <summary>
	/// Whether a model's files are being read for <see cref="LoadModelAsync"/> now. Once not (read, let go, or found missing),
	/// asking again makes it, reads it again, or says it isn't there.
	/// </summary>
	internal bool ModelReading( string path ) => !string.IsNullOrEmpty( path ) && modelReads.TryGetValue( path, out var read ) && !read.IsCompleted;

	/// <summary>A model's file as <see cref="LoadModelAsync"/> reads it, on a worker, shared with it: null where there's none.</summary>
	public Task<ModelFile> ReadModel( string path ) => modelReads.GetOrAdd( path, static ( path, device ) => device.StartRead( path ), this );

	Task<ModelFile> StartRead( string path )
	{
		Interlocked.Increment( ref readsPending );
		Interlocked.Increment( ref modelReadChanges );
		QueueWorkItem();
		// The content version as the read began, as the task's state: what Missing reads
		var content = new System.Runtime.CompilerServices.StrongBox<(int, long)>( Content.Version );
		return Read( _ =>
		{
			var admitted = false;
			try
			{
				if ( !(admitted = StartWorkItem( "read" )) ) return null;
				using var zone = Zones.ModelRead.Start();
				return ReadModelAhead( path );
			}
			finally
			{
				Interlocked.Decrement( ref readsPending );
				EndWorkItem( admitted );
			}
		}, content );
	}

	// On a worker: the model's file, and its materials' files and textures, read and decoded for the thread that makes them
	ModelFile ReadModelAhead( string path )
		=> ReadContent( path ) is { } data ? ReadModelAhead<object>( ModelFile.Read( data, Content.TryRead, () => ReadContent( path ) ), null, null ) : null;

	byte[] ReadContent( string path )
	{
		using var zone = Zones.ContentRead.Start();
		return Content.TryRead( path );
	}

	ModelFile ReadModelAhead<T>( ModelFile file, T state, Func<T, int, int, bool> hasRuntimeMaterial )
	{
		for ( int mesh = 0; mesh < file.Meshes.Count; mesh++ )
		{
			var draws = file.Meshes[mesh].DrawCalls;
			bool mayUseRuntimeMaterial = hasRuntimeMaterial is not null && file.DrawsAtLod( mesh, 0 );
			for ( int draw = 0; draw < draws.Count; draw++ )
			{
				var call = draws[draw];
				// Match BackendModel.Create: a live LOD 0 material replaces the file when the draw can't use the shadow fast path.
				if ( mayUseRuntimeMaterial && (call.Flags & MeshDrawFlags.ShadowFastPath) == 0 && hasRuntimeMaterial( state, mesh, draw ) ) continue;
				ReadMaterialAhead( file.MaterialFor( call.Material, 0 ) );
			}
		}

		return file;
	}

	void ReadMaterialAhead( string path )
	{
		if ( string.IsNullOrEmpty( path ) || readMaterials.ContainsKey( path ) ) return;
		lock ( sharedMaterials )
		{
			if ( sharedMaterials.ContainsKey( path ) ) return;
		}

		MaterialFile file;
		using ( Zones.MaterialRead.Start() )
		{
			if ( ReadContent( path ) is not { } data || ReadMaterial( data ) is not { } read ) return;
			file = read;
		}

		readMaterials.TryAdd( path, (file, Stopwatch.GetTimestamp()) );

		// Its shader too: the first load of one reads a large file, and a package's may recompile; and the render state its
		// stencil check reads (a pass module's preprocessed lines)
		if ( !string.IsNullOrEmpty( file.Shader ) )
		{
			using var zone = Zones.ShaderRead.Start();
			BackendMaterial.ReadStencilAhead( Shaders, Shaders.Load( file.Shader ), file );
		}

		foreach ( var (_, texture) in file.Textures ) ReadTextureAhead( texture, tail: StreamTextures );
	}

	void ReadTextureAhead( string path, bool tail = false )
	{
		// Nothing more once the device is going (Dispose waits for the read this is part of)
		if ( workItems.IsClosed || string.IsNullOrEmpty( path ) ) return;
		lock ( loadedTextures )
		{
			if ( loadedTextures.ContainsKey( path ) || readTextures.ContainsKey( path ) ) return;
		}

		WaitForReadAheadRoom();
		using var zone = Zones.TextureRead.Start();
		(TextureFile File, Borealis.Gpu.TextureHandle Image, Borealis.Gpu.BufferHandle Staged, long ReadAt) ahead = default;
		try
		{
			// A streamed texture's tail, unless it doesn't stream; its mips pooled until Load has written them
			ahead.File = tail ? TextureStreamer.ReadMips( Content, path, TextureFile.Tail ) : null;
			if ( ahead.File is null || (ahead.File.TopMip > 0 && !TextureStreamer.Streams( ahead.File )) )
			{
				ahead.File?.Release();
				ahead.File = null;
				ahead.File = TextureStreamer.ReadWhole( Content, path, decode: false );
			}

			if ( ahead.File is not { } texture ) return;
			var bytes = TextureStreamer.Bytes( texture, 0 );
			if ( ImageAheadBytes > 0 && texture.TopMip == 0 && texture.Format != Borealis.Gpu.Format.Unknown && bytes >= ImageAheadBytes )
			{
				// Each made only with room for it among what workers hold (UploadBudget.TryHold); without, made by the frame
				if ( Uploads.TryHold( 0, bytes ) )
				{
					ahead.Image = CreateAhead( texture, path );
					Uploads.Hold( 0, (ahead.Image.IsValid ? Gpu.MemorySizeOf( ahead.Image ) : 0) - bytes );
				}

				if ( ahead.Image.IsValid && StageAheadBytes > 0 && bytes >= StageAheadBytes && texture.Dimension != Borealis.Gpu.TextureDimension.Texture3D && Uploads.TryHold( texture.StagedBytes, 0 ) )
				{
					ahead.Staged = Stage( texture );
					Uploads.Hold( (ahead.Staged.IsValid ? Gpu.SizeOf( ahead.Staged ) : 0) - texture.StagedBytes, 0 );
				}

				// Staged, its mips are copied from there: their arrays go back now rather than wait for it to be made, which
				// held half a gigabyte of a map's lightmaps and big textures at once through Construct's load
				if ( ahead.Staged.IsValid ) texture.Release();
			}

			// Not staged: its mips decoded now, as what makes it writes them
			texture.Decode();

			lock ( loadedTextures )
			{
				ahead.ReadAt = Stopwatch.GetTimestamp();
				if ( !loadedTextures.ContainsKey( path ) && readTextures.TryAdd( path, ahead ) )
				{
					CountAhead( ahead, 1 );
					ahead = default;
				}
			}
		}
		catch ( InvalidDataException )
		{
			// Read again where it's made, which reports it
		}
		finally
		{
			ReleaseAhead( ahead );
		}
	}

	Borealis.Gpu.TextureHandle CreateAhead( TextureFile texture, string path )
	{
		try
		{
			return texture.CreateEmpty( Gpu, path );
		}
		catch ( Borealis.Gpu.GpuException )
		{
			return default;
		}
	}

	/// <summary>An upload buffer holding <paramref name="texture"/>'s mips (<see cref="StageAheadBytes"/>), or none when there's no memory for one.</summary>
	Borealis.Gpu.BufferHandle Stage( TextureFile texture )
	{
		Borealis.Gpu.BufferHandle staged = default;
		try
		{
			staged = Gpu.CreateBuffer( new Borealis.Gpu.BufferInfo { Size = texture.StagedBytes, Usage = Borealis.Gpu.BufferUsage.CopySource, Memory = Borealis.Gpu.MemoryLocation.Upload, Name = "Staged texture" } );
			texture.Stage( Gpu, staged );
			return staged;
		}
		catch ( Exception e )
		{
			if ( staged.IsValid ) Gpu.Destroy( staged );
			if ( e is not Borealis.Gpu.GpuException ) throw;
			// Written where it's made instead
			return default;
		}
	}

	void ReleaseAhead( (TextureFile File, Borealis.Gpu.TextureHandle Image, Borealis.Gpu.BufferHandle Staged, long ReadAt) ahead )
	{
		if ( ahead.Image.IsValid )
		{
			Uploads.Release( 0, Gpu.MemorySizeOf( ahead.Image ) );
			Gpu.Destroy( ahead.Image );
		}

		if ( ahead.Staged.IsValid )
		{
			Uploads.Release( Gpu.SizeOf( ahead.Staged ), 0 );
			Gpu.Destroy( ahead.Staged );
		}

		ahead.File?.Release();
	}
}
