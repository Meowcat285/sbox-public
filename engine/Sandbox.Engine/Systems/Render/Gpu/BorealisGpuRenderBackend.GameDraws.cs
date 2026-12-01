using Borealis.Backend;
using Borealis.Gpu;
using System.Runtime.InteropServices;
using GpuContext = Borealis.Gpu.GpuContext;

namespace Sandbox;

/// <summary>
/// Game code's model draws (<see cref="Graphics.DrawModel(Model, Transform, RenderAttributes)"/>, a custom object's or a
/// command list's) drawn GPU-driven inside Borealis's frame. Each draw of a compiled model whose material the scene draws
/// is queued as batches of its own instances (<see cref="GpuContext.GpuDrivenBatch.DirectSlots"/>: its transforms uploaded
/// as its batches' own <c>g_TransformBuffer</c>, its attributes as the scene converts an object's), and the queue goes as one
/// in-order <see cref="GpuContext.DrawGpuDriven"/> on the frame's context before anything else records into the list (any
/// other draw, target change, copy or dispatch, an attribute set changed under a queued draw) and at the block's end. What the
/// device leaves draws classic after it, in order.
/// </summary>
internal sealed partial class BorealisGpuRenderBackend
{
	/// <summary>
	/// Where a block's game draws can go GPU-driven: the frame's context the block's list was lent from, the target it has
	/// bound, and the layer's mode and depth bias. Set by <see cref="BorealisGpuCustomDraw"/> around a custom object's block.
	/// </summary>
	internal readonly record struct GameDrawSink( BackendContext Context, Borealis.StageTarget Target, StringToken Mode, bool DepthOnly, int DepthBias, float SlopeScaledDepthBias );

	/// <summary>The block's sink, or null: game draws then draw classic.</summary>
	internal GameDrawSink? GameDraws { get; set; }

	/// <summary>
	/// Draw game code's model draws GPU-driven where they can; off (the default) draws them classic. On with
	/// <c>-gpudriven-gamedraws</c>: each queue goes as a GPU-driven call of its own, and a call of a few batches costs more
	/// than the classic draws it replaces (Mow the Lawn: about 7 calls of 2 batches a frame, ~0.3 ms), so it waits for
	/// queues that last across a run's blocks.
	/// </summary>
	internal static bool GameDrawsGpuDriven = Utility.CommandLine.HasSwitch( "-gpudriven-gamedraws" );

	/// <summary>Game draws drawn GPU-driven, left classic by the device, and the calls they went in, since these were zeroed (tests, diagnostics).</summary>
	internal int GameDrawsQueued, GameDrawsLeft, GameDrawFlushes;

	/// <summary>Tests: the device leaves every queued batch, so each draws its classic way after the call.</summary>
	internal static bool LeaveGameDrawsForTest;

	// The block's attributes' version once the frame set it up: anything set on it after is the game's, which the GPU-driven
	// draw wouldn't see, so such a block's draws stay classic
	int blockSetupVersion = int.MinValue;

	/// <summary>The block's attributes are set up: what's set on them from now on is game code's (<see cref="BorealisGpuFrame.RunInFrame"/>).</summary>
	internal void MarkBlockSetup() => blockSetupVersion = blockAttributes?.Managed?.Version ?? int.MinValue;

	/// <summary>An engine set's attributes as the scene converts an object's (set by Sandbox.Rendering); null where it can't.</summary>
	internal static Func<BorealisGpuRenderBackend, RenderAttributes, Borealis.ShaderParameters> ObjectParametersOf { get; set; }

	// A queued draw's classic way, for what the device leaves: its instance ids are made only then, from its first transform
	// slot, so a later draw growing the ids (InstanceIds) can't leave it naming a buffer gone
	readonly record struct QueuedClassic( ModelGeometry Geometry, ModelDraw Draw, RenderAttributes Attributes, int Instances, BufferHandle Transforms, int FirstSlot );

	GpuContext.GpuDrivenBatch[] queuedBatches = new GpuContext.GpuDrivenBatch[16];
	QueuedClassic[] queuedClassic = new QueuedClassic[16];
	bool[] queuedDrawn = new bool[16];
	int queuedCount;
	GameDrawSink queuedSink;
	bool flushingGameDraws;

	// The engine sets and materials queued draws read, each once, marked QueuedRead: game code changing one draws the queue
	// first (ManagedRenderAttributes.WritingQueued, Material.ChangingQueued), so each draw reads what was set when it was made
	readonly List<ManagedRenderAttributes> queuedSets = new();
	readonly List<Material> queuedMaterials = new();

	// The backend whose queue a change to a marked set or material draws first (the main thread's, the one queuing)
	static BorealisGpuRenderBackend queuing;

	static void FlushQueuing()
	{
		if ( ThreadSafe.IsMainThread ) queuing?.FlushGameDraws();
	}

	// Upload chunks borrowed as buffers, and each own set with a chunk as its g_TransformBuffer, kept while used
	readonly Dictionary<BufferHandle, Borealis.GpuBuffer> borrowedUploads = new();
	readonly Dictionary<(Borealis.ShaderParameters Own, BufferHandle Chunk), (Borealis.ShaderParameters Set, ulong Frame)> transformSets = new();
	ulong transformSetsSwept;

	static readonly StringToken TransformBufferName = new( "g_TransformBuffer" );

	/// <summary>
	/// Queue <paramref name="transforms"/> instances of <paramref name="geometry"/> as GPU-driven batches, when the block has a
	/// sink and everything about the draw can go that way; false, queuing nothing, when it draws classic.
	/// </summary>
	bool TryQueueGameDraw( ModelGeometry geometry, ReadOnlySpan<Transform> transforms, RenderAttributes attributes, out string classicWhy )
	{
		classicWhy = Classic( geometry, transforms, attributes );
		if ( classicWhy is not null ) CollectionsMarshal.GetValueRefOrAddDefault( GameDrawsClassic, classicWhy, out _ )++;
		return classicWhy is null;
	}

	/// <summary>Game model draws drawn classic since this was cleared, by why (tests, diagnostics).</summary>
	internal readonly Dictionary<string, int> GameDrawsClassic = new();

	// Queue the draw, or say why it draws classic
	string Classic( ModelGeometry geometry, ReadOnlySpan<Transform> transforms, RenderAttributes attributes )
	{
		if ( geometry.Mesh is null ) return "game draw: a model made in code (read back)";
		if ( !GameDrawsGpuDriven ) return "game draw: classic by choice";
		if ( GameDraws is not { } sink || list is null || flushingGameDraws ) return "game draw: a model outside a custom object's block";
		if ( !sink.Context.GpuDriven ) return "game draw: the frame doesn't draw GPU-driven";
		if ( GameDrawStateMismatch( sink ) is { } mismatch ) return mismatch;

		// What game code set on the block over the frame's own, which the draw reads under its own and the device's wouldn't
		var block = blockAttributes?.Managed;
		if ( block is not null && block.Version != blockSetupVersion ) return "game draw: values set on the block";

		var own = attributes?.Managed;
		if ( own is null && attributes is not null ) return "game draw: native attributes";
		if ( ReferenceEquals( own, block ) ) own = null;

		// Every draw's material as the scene draws it, else the whole model classic
		var draws = geometry.Draws;
		var materials = 0;
		foreach ( var draw in draws )
		{
			if ( draw.Material is null ) continue;
			if ( !draw.FromMesh || SceneMaterial?.Invoke( this, draw.Material ) is null ) return "game draw: a material the scene doesn't draw";
			materials++;
		}

		if ( materials == 0 ) return null;

		if ( queuedCount > 0 && !SameSink( queuedSink, sink ) ) FlushGameDraws();
		var ownParameters = own is null ? null : ObjectParametersOf?.Invoke( this, attributes );
		if ( own is not null && ownParameters is null ) return "game draw: attributes the scene can't convert";

		var upload = list.AllocateUpload( transforms.Length * TransformSize, TransformSize );
		var entries = MemoryMarshal.Cast<byte, Rendering.GpuInstanceTransform>( upload.Data );
		for ( int i = 0; i < transforms.Length; i++ ) entries[i] = InstanceTransform( transforms[i] );
		var first = (int)(upload.Offset / TransformSize);
		var set = TransformSet( ownParameters, upload.Buffer );

		queuedSink = sink;
		queuing = this;
		ManagedRenderAttributes.WritingQueued ??= FlushQueuing;
		Material.ChangingQueued ??= FlushQueuing;
		MarkQueued( own );
		MarkQueued( block );
		foreach ( var draw in draws )
		{
			if ( draw.Material is null ) continue;
			if ( !draw.Material.QueuedRead )
			{
				draw.Material.QueuedRead = true;
				queuedMaterials.Add( draw.Material );
			}

			var material = SceneMaterial( this, draw.Material );
			AskWhole( material );
			var strip = sink.DepthOnly && !draw.MeshDraw.Translucent && !draw.MeshDraw.AlphaTest && !Borealis.RenderMesh.IsAlphaTest( material );
			var batch = new GpuContext.GpuDrivenBatch( material, geometry.Mesh, draw.MeshDraw, null, strip, -1, transforms.Length, first, (long)(draw.Geometry.Count / 3) * transforms.Length, null,
				Instances: true, OwnAttributes: set, DirectSlots: true );
			Queue( batch, new QueuedClassic( geometry, draw, attributes, transforms.Length, upload.Buffer, first ) );
		}

		return null;
	}

	/// <summary>
	/// Whether what the graphics context has bound is what the frame's context draws into: the sink's target, slice, sRGB
	/// writes, viewport and depth range, no tools pass, overlay stencil or depth bias of its own.
	/// </summary>
	string GameDrawStateMismatch( in GameDrawSink sink )
	{
		var target = sink.Target;
		var color = (target.Color as BackendTexture)?.Handle ?? default;
		var depth = (target.Depth as BackendTexture)?.Handle ?? default;
		if ( context.Target != color || context.Depth != depth || context.DepthSlice != target.DepthSlice ) return "game draw: into a target of its own";
		if ( color.IsValid && context.SrgbWrite != target.SrgbWrite ) return "game draw: sRGB writes of its own";
		var viewport = context.Viewport;
		var rect = target.Viewport;
		if ( viewport.X != rect.Left || viewport.Y != rect.Top || viewport.Z != rect.Width || viewport.W != rect.Height ) return "game draw: a viewport of its own";
		var range = target.MaxZ > target.MinZ ? (target.MinZ, target.MaxZ) : (0f, 1f);
		if ( DepthRange != range ) return "game draw: a depth range of its own";
		if ( drawer.ToolsPass != Borealis.ToolsPass.None ) return "game draw: a tools view";
		if ( drawer.OverlayStencil != Borealis.Gpu.OverlayStencil.None ) return "game draw: overlay stencil";
		if ( DepthBias != (sink.DepthBias, sink.SlopeScaledDepthBias) ) return "game draw: a depth bias of its own";
		return CullInstances && CullView is not null ? "game draw: instances culled (-instance-cull)" : null;
	}

	static bool SameSink( in GameDrawSink a, in GameDrawSink b ) => ReferenceEquals( a.Context, b.Context ) && ReferenceEquals( a.Target.Color, b.Target.Color ) && ReferenceEquals( a.Target.Depth, b.Target.Depth )
		&& a.Target.DepthSlice == b.Target.DepthSlice && a.Mode == b.Mode && a.DepthOnly == b.DepthOnly && a.DepthBias == b.DepthBias && a.SlopeScaledDepthBias == b.SlopeScaledDepthBias;

	void MarkQueued( ManagedRenderAttributes set )
	{
		if ( set is null || set.QueuedRead ) return;
		set.QueuedRead = true;
		queuedSets.Add( set );
	}

	// The queue's sets and materials no longer read by it
	void UnmarkQueued()
	{
		foreach ( var set in queuedSets ) set.QueuedRead = false;
		foreach ( var material in queuedMaterials ) material.QueuedRead = false;
		queuedSets.Clear();
		queuedMaterials.Clear();
		if ( ReferenceEquals( queuing, this ) ) queuing = null;
	}

	// Colour and depth attachment writes before, attachment reads and writes after: two scopes drawing into the same
	// attachments in a row (the graphics context's, then the frame's, and back) with no layout change between them
	void AttachmentDependency() => list.Barrier( PipelineStage.ColorTargetOutput | PipelineStage.EarlyFragmentTests | PipelineStage.LateFragmentTests, MemoryAccess.ColorTargetWrite | MemoryAccess.DepthTargetWrite,
		PipelineStage.ColorTargetOutput | PipelineStage.EarlyFragmentTests | PipelineStage.LateFragmentTests, MemoryAccess.ColorTargetRead | MemoryAccess.ColorTargetWrite | MemoryAccess.DepthTargetRead | MemoryAccess.DepthTargetWrite );

	void Queue( in GpuContext.GpuDrivenBatch batch, in QueuedClassic classic )
	{
		if ( queuedCount == queuedBatches.Length )
		{
			Array.Resize( ref queuedBatches, queuedCount * 2 );
			Array.Resize( ref queuedClassic, queuedCount * 2 );
			Array.Resize( ref queuedDrawn, queuedCount * 2 );
		}

		queuedBatches[queuedCount] = batch;
		queuedClassic[queuedCount] = classic;
		queuedCount++;
		GameDrawsQueued++;
	}

	/// <summary>
	/// <paramref name="own"/> (a draw's converted attributes, or none) with <paramref name="chunk"/>, an upload chunk, as its
	/// <c>g_TransformBuffer</c>: one set per pair, kept while drawn with, so the buckets and records made of it last.
	/// </summary>
	Borealis.ShaderParameters TransformSet( Borealis.ShaderParameters own, BufferHandle chunk )
	{
		var frame = gpu.FrameNumber;
		if ( frame != transformSetsSwept ) SweepTransformSets( frame );

		if ( transformSets.TryGetValue( (own, chunk), out var known ) )
		{
			if ( known.Frame != frame ) transformSets[(own, chunk)] = (known.Set, frame);
			return known.Set;
		}

		if ( !borrowedUploads.TryGetValue( chunk, out var buffer ) )
		{
			var size = gpu.SizeOf( chunk );
			borrowedUploads[chunk] = buffer = services.BorrowBuffer( chunk, (int)Math.Min( size / TransformSize, int.MaxValue ), TransformSize, "Game draw transforms" );
		}

		var set = services.CreateParameters();
		((BackendParameters)set).Parent = own as BackendParameters;
		set.Set( TransformBufferName, buffer );
		transformSets[(own, chunk)] = (set, frame);
		return set;
	}

	readonly List<(Borealis.ShaderParameters, BufferHandle)> staleTransformSets = new();

	// Sets not drawn with for a few frames go, and the chunks none of the rest use
	void SweepTransformSets( ulong frame )
	{
		transformSetsSwept = frame;
		if ( transformSets.Count == 0 ) return;
		staleTransformSets.Clear();
		foreach ( var (key, value) in transformSets )
		{
			if ( value.Frame + 4 < frame ) staleTransformSets.Add( key );
		}

		if ( staleTransformSets.Count == 0 ) return;
		foreach ( var key in staleTransformSets ) transformSets.Remove( key );
		foreach ( var (_, chunk) in staleTransformSets )
		{
			var used = false;
			foreach ( var (key, _) in transformSets ) used |= key.Chunk == chunk;
			if ( !used ) borrowedUploads.Remove( chunk );
		}
	}

	/// <summary>
	/// Draw the queued game draws as one in-order GPU-driven call on the frame's context, between the graphics context's
	/// work: its scope ended and the attachments' layouts handed over first, taken back after, and the list's bound state
	/// forgotten so the graphics context binds again. What the device leaves draws classic after, in order.
	/// </summary>
	internal void FlushGameDraws()
	{
		if ( queuedCount == 0 || flushingGameDraws ) return;
		flushingGameDraws = true;
		GameDrawFlushes++;
		var count = queuedCount;
		var drawn = queuedDrawn.AsSpan( 0, count );
		drawn.Clear();
		try
		{
			if ( !LeaveGameDrawsForTest ) DrawQueuedGpuDriven( queuedSink, drawn );

			// What the device left, in order, the classic way
			var census = CensusContext;
			for ( int i = 0; i < count; i++ )
			{
				if ( drawn[i] ) continue;
				GameDrawsLeft++;
				var classic = queuedClassic[i];
				var lent = drawer.InstanceIds;
				drawer.InstanceIds = InstanceIds( classic.FirstSlot, classic.Instances );
				try
				{
					DrawModelDraw( classic.Geometry, classic.Draw, classic.Attributes, classic.Instances, default, 0, classic.Transforms, census, "game draw: a model the device left" );
				}
				finally
				{
					drawer.InstanceIds = lent;
				}
			}
		}
		finally
		{
			Array.Clear( queuedBatches, 0, count );
			Array.Clear( queuedClassic, 0, count );
			queuedCount = 0;
			UnmarkQueued();
			flushingGameDraws = false;
		}
	}

	// The queue as one in-order GPU-driven call on the frame's context
	void DrawQueuedGpuDriven( in GameDrawSink sink, Span<bool> drawn )
	{
		var frameContext = sink.Context;
		var target = sink.Target;
		context.Finish();
		HandLayout( target.Color, toFrame: true );
		HandLayout( target.Depth, toFrame: true );
		HandLayout( target.Normals, toFrame: true );
		AttachmentDependency();
		frameContext.Reclaim();
		frameContext.RestoreBound();

		var inOrder = frameContext.GpuDrivenInOrder;
		frameContext.GpuDrivenInOrder = true;
		try
		{
			frameContext.DrawGpuDriven( sink.Mode, queuedBatches.AsSpan( 0, drawn.Length ), default, null, sink.DepthBias, sink.SlopeScaledDepthBias, drawn );
		}
		finally
		{
			frameContext.GpuDrivenInOrder = inOrder;
		}

		// Back to the graphics context: the frame's scope closed and its view set bound, as when it was lent
		frameContext.Lend();
		HandLayout( target.Color, toFrame: false );
		HandLayout( target.Depth, toFrame: false );
		HandLayout( target.Normals, toFrame: false );
		AttachmentDependency();
		list.EndNative();
	}

	/// <summary>Tell the frame's context where the graphics context left <paramref name="texture"/>, or the other way round.</summary>
	void HandLayout( Borealis.GpuTexture texture, bool toFrame )
	{
		if ( texture is not BackendTexture backing || queuedSink.Context is not { } frameContext ) return;
		if ( toFrame )
		{
			if ( context.Tracks( backing.Handle ) ) frameContext.SetLayout( backing, context.LayoutOf( backing.Handle ) );
		}
		else context.Track( backing.Handle, frameContext.LayoutOf( backing ) );
	}

	/// <summary>Drop what's queued without drawing it (a block that failed): nothing of it reaches the list.</summary>
	void DropGameDraws()
	{
		Array.Clear( queuedBatches, 0, queuedCount );
		Array.Clear( queuedClassic, 0, queuedCount );
		queuedCount = 0;
		UnmarkQueued();
	}

	/// <summary>Forget the borrowed upload chunks and the sets made with them (the device's frame state let go).</summary>
	void ReleaseGameDrawSets()
	{
		DropGameDraws();
		transformSets.Clear();
		borrowedUploads.Clear();
	}
}
