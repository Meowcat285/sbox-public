using Borealis.Gpu;
using Borealis.Source2.Shaders;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Backend;

/// <summary>
/// Compute pipelines the frames after a load make whatever the map, and the parts of graphics pipelines they draw with
/// (the composite morph atlas's), queued as the load starts so the device's builders make them behind the loading screen
/// (<see cref="QueueLoadPipelines"/>).
/// </summary>
public sealed partial class BackendDevice
{
	/// <summary>
	/// Whether a load queues the compute pipelines its first frames make whatever the map (on unless
	/// <c>BOREALIS_LOAD_PIPELINES=0</c>, to compare).
	/// </summary>
	public static bool QueuesLoadPipelines { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_LOAD_PIPELINES" ) != "0";

	/// <summary>The cube capture's filter shader (<see cref="CubeCapture"/>).</summary>
	internal const string CubeFilterShader = "shaders/passes/lighting/envmap_filtering_cs.shader";

	// The filter's variants a capture dispatches (CubeCapture.Filter): the downsample, then GGX at either quality
	static readonly (string Name, int Value)[][] cubeFilterCombos =
	[
		[("D_PASS", 0), ("D_QUALITY", 0)],
		[("D_PASS", 1), ("D_QUALITY", 0)],
		[("D_PASS", 1), ("D_QUALITY", 1)],
	];

	// Compute shaders dispatched through a material object (BackendContext.Dispatch: the engine's line renderer's, the frame
	// buffer copy's masks and mips), with the combos they're dispatched with
	static readonly (string Shader, (string Name, int Value)[] Combos)[] objectDispatches =
	[
		("shaders/passes/frame/line_cs.shader", []),
		("shaders/passes/frame/depthaware_mask_cs.shader", []),
		("shaders/passes/frame/framecopy_mask_cs.shader", [("D_COPY", 1)]),
		("shaders/passes/frame/framecopy_mask_cs.shader", [("D_COPY", 2)]),
		("shaders/passes/frame/framecopy_mask_cs.shader", [("D_COPY", 3)]),
		("shaders/passes/frame/framecopy_mips_cs.shader", []),
		("shaders/passes/frame/framecopy_tail_cs.shader", []),
		("shaders/passes/frame/downsample_cs.shader", [("D_DOWNSAMPLE_METHOD", 1)]),
		// The depth chain (SharedPasses.BuildDepthChain): min/max, fused with the depth's resolve or not, from multisampled
		// depth (the main view) or not (an envmap capture face, whose first frame after a load made them inline)
		("shaders/passes/frame/downsample_spd.shader", [("D_DOWNSAMPLE_METHOD", 5), ("D_FUSED_DEPTH", 1), ("D_MSAA", 0)]),
		("shaders/passes/frame/downsample_spd.shader", [("D_DOWNSAMPLE_METHOD", 5), ("D_FUSED_DEPTH", 0), ("D_MSAA", 0)]),
		("shaders/passes/frame/downsample_spd.shader", [("D_DOWNSAMPLE_METHOD", 5), ("D_FUSED_DEPTH", 1), ("D_MSAA", 1)]),
		("shaders/passes/frame/downsample_spd.shader", [("D_DOWNSAMPLE_METHOD", 5), ("D_FUSED_DEPTH", 0), ("D_MSAA", 1)]),
		("shaders/passes/frame/depthresolve_cs.shader", [("D_MSAA", 0), ("D_CONSERVATIVE_QUARTER", 0)]),
		("shaders/passes/frame/depthresolve_cs.shader", [("D_MSAA", 1), ("D_CONSERVATIVE_QUARTER", 0)]),
		// Skinning (BackendContext.DispatchSkinning), plain and deformed: the first skinned model drawn after a load made it
		("shaders/passes/frame/skinning_cs.shader", [("D_MORPH", 0), ("D_DEFORMATION_VOLUME", 0)]),
		("shaders/passes/frame/skinning_cs.shader", [("D_MORPH", 1), ("D_DEFORMATION_VOLUME", 0)]),
		("shaders/passes/frame/skinning_cs.shader", [("D_MORPH", 0), ("D_DEFORMATION_VOLUME", 1)]),
		// Screen-space reflections (ScreenSpaceReflectionsPass.Trace): the classify, then the intersect and the upscale, with
		// the G-buffer's normals multisampled or not. The load's last frames made them on the render thread (60-210 ms each
		// with an empty driver cache, 0.3 s before the load ended on Mow)
		("shaders/passes/lighting/screen_space_reflections_classify_cs.shader", [("D_MSAA_NORMALS", 1)]),
		("shaders/passes/lighting/screen_space_reflections_classify_cs.shader", [("D_MSAA_NORMALS", 0)]),
		("shaders/passes/lighting/screen_space_reflections_cs.shader", [("D_PASS", 1), ("D_MSAA_NORMALS", 1)]),
		("shaders/passes/lighting/screen_space_reflections_cs.shader", [("D_PASS", 2), ("D_MSAA_NORMALS", 1)]),
		("shaders/passes/lighting/screen_space_reflections_cs.shader", [("D_PASS", 1), ("D_MSAA_NORMALS", 0)]),
		("shaders/passes/lighting/screen_space_reflections_cs.shader", [("D_PASS", 2), ("D_MSAA_NORMALS", 0)]),
	];

	// GPU-driven visibility's compute (BackendContext.GpuDriven: the cull, the ids' mark at either sample count and the
	// mask's clear, the compaction's five kinds, the meshlet cull), each dispatched through a material object
	static readonly (string Shader, (string Name, int Value)[] Combos)[] gpuDrivenDispatches =
	[
		("shaders/passes/gpu_driven/borealis_gpu_driven_cull_cs.shader", []),
		("shaders/passes/gpu_driven/borealis_gpu_driven_mark_cs.shader", [("D_MSAA", 0)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_mark_cs.shader", [("D_MSAA", 1)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_mark_cs.shader", [("D_MASK_CLEAR", 1)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 0)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 1)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 2)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 3)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 4)]),
		("shaders/passes/gpu_driven/borealis_meshlet_cull_cs.shader", []),
		("shaders/passes/gpu_driven/borealis_meshlet_cull_cs.shader", [("D_SORT", 1)]),
	];

	// Graphics draws a frame after a load makes whatever the map, drawn through a material object (ShaderDrawer.Draw): the
	// composite morph atlas's two passes (MorphAtlas.Generate), 47 + 62 ms of the render thread in a capture face after a load
	static readonly (string Shader, (string Name, int Value)[] Combos, Format Color, VertexStreamLayout Layout)[] objectDraws =
	[
		(MorphAtlas.Shader, [("D_COMPOSITETYPE", 0)], Format.RGBA16Float, MorphAtlas.Layout),
		(MorphAtlas.Shader, [("D_COMPOSITETYPE", 1)], Format.RGBA16Float, MorphAtlas.Layout),
	];

	Task loadPipelines;
	volatile bool stopLoadPipelines;

	// What the load's worker did with each pipeline, for its line in the log
	readonly List<string> loadPipelinesSaid = new();

	/// <summary>
	/// As a load starts (<see cref="Loading"/>), the compute pipelines its first frames make whatever the map are made on the
	/// device's builders (<see cref="Device.QueueComputePipeline"/>), their variants on a worker: the resident cull's, the
	/// cube capture filter's, the engine's line renderer's, the frame buffer copy's, the depth chain's,
	/// skinning's, screen-space reflections' and GPU-driven visibility's. Made where
	/// they're first dispatched, each took 0.04-0.6 s of the render thread around a load with an empty driver cache.
	/// Each load (a pipeline once made isn't queued again); the load waits behind its screen for them
	/// (<see cref="CompilingShaders"/>).
	/// </summary>
	internal void QueueLoadPipelines()
	{
		if ( !QueuesLoadPipelines || loadPipelines is { IsCompleted: false } ) return;
		var cull = GpuDrivenResidentCull ? ResidentCullShader : null;
		var library = Shaders;
		var gpu = Gpu;
		var objects = MaterialCache;
		var info = Passes.Info;
		var gpuDriven = GpuDriven;
		loadPipelines = Task.Run( () =>
		{
			loadPipelinesSaid.Clear();
			if ( cull is not null ) Queue( gpu, library, cull, [], null, objectsWithConstants: objects );
			if ( library.Load( CubeFilterShader ) is { } filter )
			{
				foreach ( var combos in cubeFilterCombos ) Queue( gpu, library, filter, combos, null );
			}

			foreach ( var (path, combos) in gpuDriven ? objectDispatches.Concat( gpuDrivenDispatches ) : objectDispatches )
			{
				if ( !stopLoadPipelines && library.Load( path ) is { } shader ) Queue( gpu, library, shader, combos, objects );
			}

			foreach ( var (path, combos, color, layout) in objectDraws )
			{
				if ( !stopLoadPipelines && library.Load( path ) is { } shader ) QueueParts( gpu, library, shader, combos, color, layout, objects, loadPipelinesSaid );
			}

			info?.Invoke( $"Borealis.Gpu: a load queued {loadPipelinesSaid.Count} pipelines ahead: {string.Join( "; ", loadPipelinesSaid )}" );
			loadPipelinesSaid.Clear();
		} );
	}

	// Graphics draws the menu's first frame makes through a material object (the UI's batched boxes, ShaderDrawer.Draw), with
	// their combos, target format and vertex layout: made there, the box pipeline took 1.1 s of the render thread before the
	// menu showed with an empty driver cache
	static readonly (string Shader, (string Name, int Value)[] Combos, Format Color, VertexStreamLayout Layout)[] startupDraws =
	[
		("shaders/ui/ui_cssbox_batched.shader", [], Format.RGBA8Unorm, null),
	];

	// The engine's own .shader draws redrawn every frame whatever the game: the UI's, post processing's, sprites' and lines'.
	// Their stand-ins (ShaderDrawer.StandIns) are made as the device starts, so their first draws draw with them while their
	// own variants and pipelines are made
	static readonly string[] standInShaders =
	[
		"shaders/ui/ui_cssbox_batched.shader",
		"shaders/ui/ui_cssbox.shader",
		"shaders/ui/ui_text.shader",
		"shaders/ui/ui_basic.shader",
		"shaders/ui/ui_filter.shader",
		"shaders/ui/ui_backdropfilter.shader",
		"shaders/ui/ui_borderwrap.shader",
		"shaders/ui/ui_dropshadow.shader",
		"shaders/postprocess/pp_uber.shader",
		"shaders/postprocess/pp_vignette.shader",
		"shaders/sprite/sprite_ps.shader",
		"shaders/line.shader",
	];

	Task startupPipelines;

	/// <summary>
	/// As the device starts, the pipelines the menu's first frame makes whatever the game are made ahead on the device's
	/// builders (<see cref="Device.WarmGraphicsPipeline"/>), their variants on a worker: the UI's. Then, for each mode of the
	/// engine's own .shader draws (<see cref="standInShaders"/>), its stand-in and its variant with every dynamic combo at its
	/// first value, their shader parts queued (<see cref="ShaderDrawer.QueueStandInParts"/>), so a first draw that finds its
	/// own not made yet draws with the stand-in, linked at once. Once a run.
	/// </summary>
	public void QueueStartupPipelines()
	{
		if ( !QueuesLoadPipelines || startupPipelines is not null ) return;
		var library = Shaders;
		var gpu = Gpu;
		var objects = MaterialCache;
		var info = Passes.Info;
		var passes = Passes;
		startupPipelines = Task.Run( () =>
		{
			foreach ( var (path, combos, color, layout) in startupDraws )
			{
				if ( !stopLoadPipelines && library.Load( path ) is { } shader ) QueueParts( gpu, library, shader, combos, color, layout, objects, null );
			}

			if ( !ShaderDrawer.StandIns ) return;
			var started = System.Diagnostics.Stopwatch.GetTimestamp();
			var made = new List<string>();
			foreach ( var path in standInShaders )
			{
				if ( stopLoadPipelines || library.Load( path ) is not { } shader ) continue;
				try
				{
					var keyed = KeyedCombos( passes.ModuleOf( shader ) );
					foreach ( var mode in shader.Modes )
					{
						// Every value of the combos the stand-in keys by, when there are few (a sprite's opaque and text); else their first
						var standIns = 0;
						foreach ( var combos in keyed )
						{
							if ( library.MakeStandIn( shader, mode.Name, name => Combo( combos, name ) ) is not { } standIn ) break;
							ShaderDrawer.QueueStandInParts( gpu, standIn );
							standIns++;
						}

						// Its own variant with the first values, made here so its draws find it where they're drawn; its parts, where it has
						// no stand-in to draw meanwhile
						ShaderVariant own;
						using ( PassModules.WaitHere() ) own = library.Variant( shader, mode.Name, [], static _ => null, static _ => null, false, out _ );
						if ( standIns == 0 ) ShaderDrawer.QueueStandInParts( gpu, own );
						made.Add( $"{System.IO.Path.GetFileNameWithoutExtension( shader.Name )} {mode.Name} ({(standIns == 0 ? "own" : $"{standIns}")})" );
					}

					library.MadeAhead( shader );
				}
				catch ( Exception e ) when ( e is not OutOfMemoryException )
				{
					// Its draws make theirs where they're drawn, which reports what's wrong
					made.Add( $"{System.IO.Path.GetFileNameWithoutExtension( shader.Name )}: {e.GetType().Name} {e.Message}" );
				}
			}

			info?.Invoke( $"Borealis.Gpu: made {made.Count} stand-ins ahead in {System.Diagnostics.Stopwatch.GetElapsedTime( started ).TotalMilliseconds:F0} ms: {string.Join( "; ", made )}" );
		} );
	}

	/// <summary>Whether the load's queued pipelines (<see cref="QueueLoadPipelines"/>) are still being made.</summary>
	internal bool LoadPipelinesPending => loadPipelines is { IsCompleted: false } || Gpu.ComputePipelinesQueued > 0;

	/// <summary>At dispose: the worker making the load's variants stops, and is waited for, before the device goes.</summary>
	void StopLoadPipelines()
	{
		stopLoadPipelines = true;
		try
		{
			loadPipelines?.Wait();
			startupPipelines?.Wait();
		}
		catch ( AggregateException )
		{
			// Its failures are the dispatches' to report
		}
	}

	/// <summary>Waits for the load's pipelines' variants to be made and queued, for tests.</summary>
	internal void WaitForLoadPipelinesQueued() => loadPipelines?.Wait();

	// The variant a dispatch with these combos makes (ShaderDrawer.Variant, no material, no specialization), once its module
	// is compiled, and its pipeline queued: with the sets of its material object from the device's cache, as
	// ShaderDrawer.BindForDispatch makes it, or (no cache) the variant's own, as a dispatch by reflection does. The resident
	// cull dispatches one with material constants through a material object (objectsWithConstants), others by reflection
	void Queue( Device gpu, ShaderLibrary library, ShaderFile shader, (string Name, int Value)[] combos, MaterialObjectCache objects, MaterialObjectCache objectsWithConstants = null )
	{
		try
		{
			for ( var tries = 0; tries < 2400 && !stopLoadPipelines; tries++ )
			{
				var variant = library.Variant( shader, shader.Modes[0].Name, [], name => Combo( combos, name ), static _ => null, false, out var pending );
				// A module still compiling (Slang at run time) gives its programs' variant, or none: waited for
				if ( !pending && variant?.Compute?.Bytecode is null )
				{
					loadPipelinesSaid.Add( $"{System.IO.Path.GetFileNameWithoutExtension( shader.Name )}: no compute variant" );
					return;
				}
				if ( !pending )
				{
					if ( objectsWithConstants is not null && System.Linq.Enumerable.Any( variant.Resources, r => r.Kind == ShaderResourceKind.MaterialConstants ) ) objects = objectsWithConstants;
					var queued = gpu.QueueComputePipeline( ShaderDrawer.ComputeInfo( variant, objects?.LayoutOf( variant, immediate: true ).Sets ) );
					loadPipelinesSaid.Add( $"{System.IO.Path.GetFileNameWithoutExtension( shader.Name )} {string.Join( ' ', combos.Select( c => $"{c.Name}={c.Value}" ) )}{(objects is null ? "" : " (object)")}{(queued ? "" : " (not queued)")}" );
					return;
				}

				Thread.Sleep( 50 );
			}
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			// Made where it's dispatched instead, which reports what's wrong
			loadPipelinesSaid.Add( $"{System.IO.Path.GetFileNameWithoutExtension( shader.Name )}: {e.GetType().Name} {e.Message}" );
		}
	}

	// The pipeline a draw with these combos makes through a material object (ShaderDrawer.BindForDraw: one colour target, no
	// depth, one sample, a triangle list, no instance ids), made ahead on the builders once its variant is made
	// (Device.WarmGraphicsPipeline: its parts, or the whole pipeline into the pipeline cache), so the draw only links it or
	// finds it cached. Said into said, when given
	void QueueParts( Device gpu, ShaderLibrary library, ShaderFile shader, (string Name, int Value)[] combos, Format color, VertexStreamLayout layout, MaterialObjectCache objects, List<string> said )
	{
		try
		{
			for ( var tries = 0; tries < 2400 && !stopLoadPipelines; tries++ )
			{
				var variant = library.Variant( shader, shader.Modes[0].Name, [], name => Combo( combos, name ), static _ => null, false, out var pending );
				if ( !pending && variant?.Vertex?.Bytecode is null )
				{
					said?.Add( $"{System.IO.Path.GetFileNameWithoutExtension( shader.Name )}: no graphics variant" );
					return;
				}
				if ( !pending )
				{
					var info = ShaderDrawer.GraphicsInfo( variant, color, Format.Unknown, 1, layout, PrimitiveTopology.TriangleList, objects.LayoutOf( variant, immediate: true ).Sets, false, OverlayStencil.None );
					gpu.WarmGraphicsPipeline( info );
					said?.Add( $"{System.IO.Path.GetFileNameWithoutExtension( shader.Name )} {string.Join( ' ', combos.Select( c => $"{c.Name}={c.Value}" ) )} (ahead)" );
					return;
				}

				Thread.Sleep( 50 );
			}
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			// Made where it's drawn instead, which reports what's wrong
			said?.Add( $"{System.IO.Path.GetFileNameWithoutExtension( shader.Name )}: {e.GetType().Name} {e.Message}" );
		}
	}

	/// <summary>
	/// The values a module's stand-ins are made ahead with: every combination of the dynamic combos its generic forms still key
	/// by (<see cref="Sandbox.ShaderCompiler.PassModule.Generic"/>) when there are at most four, else only their first values.
	/// </summary>
	static List<(string Name, int Value)[]> KeyedCombos( Sandbox.ShaderCompiler.PassModule module )
	{
		List<(string Name, int Value)[]> first = [[]];
		if ( module is null ) return first;
		var kinds = new[] { Sandbox.ShaderCompiler.StageKind.Vertex, Sandbox.ShaderCompiler.StageKind.Pixel };
		var runtime = kinds.SelectMany( k => module.Generic( k )?.Runtime ?? [] ).ToHashSet( StringComparer.Ordinal );
		var keyed = kinds.SelectMany( module.Combos ).Where( c => !c.Static && c.Name != Sandbox.ShaderCompiler.PassModule.GpuDrivenCombo && !runtime.Contains( c.Name ) )
			.DistinctBy( c => c.Name ).ToList();
		if ( keyed.Count == 0 || keyed.Aggregate( 1L, ( n, c ) => n * (c.Max - c.Min + 1) ) > 4 ) return first;

		var all = new List<(string Name, int Value)[]> { Array.Empty<(string Name, int Value)>() };
		foreach ( var combo in keyed ) all = all.SelectMany( set => Enumerable.Range( combo.Min, combo.Max - combo.Min + 1 ).Select( v => set.Append( (combo.Name, v) ).ToArray() ) ).ToList();
		return all;
	}

	static int? Combo( (string Name, int Value)[] combos, string name )
	{
		foreach ( var (combo, value) in combos )
		{
			if ( combo == name ) return value;
		}

		return null;
	}
}
