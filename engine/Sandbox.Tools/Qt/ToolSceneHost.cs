using System;
using System.Runtime.InteropServices;

namespace Editor;

/// <summary>
/// <c>IToolSceneHost</c> (src/public/toolscene/itoolscenehost.h): what managed code does for the native tools' scenes, so
/// native tools keep no scene objects of their own. Native asks for the table once per tool module
/// (<c>ManagedHook( "GetToolSceneHost" )</c>) and calls it to add and remove what it draws. Overlays now: each native
/// <c>CToolSceneOverlay</c> (a vertex list, text, axis, grid, frustum, bounding box, hitboxes, point cloud, Hammer's grid)
/// is kept here by world, and the world's views pull its geometry and text each frame
/// (<see cref="ToolSceneViews.ToolOverlays.GatherOverlays(SceneWorld, ToolSceneViews.ToolSelection)"/>). Mesh objects: a
/// native scene object hands over the CPU vertices and indices it draws (<see cref="Mesh"/>), which are copied into
/// <see cref="ToolMeshes"/>; views draw them as models or tool lines.
/// </summary>
internal static unsafe class ToolSceneHost
{
	/// <summary><c>IToolSceneHost</c>, as native lays it out.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct Table
	{
		public const int CurrentVersion = 2;

		public int Version;
		public int Padding;

		/// <summary>World (managed handle), overlay, its geometry and text pulls. Returns the overlay's handle, 0 for no world.</summary>
		public delegate* unmanaged< int, IntPtr, IntPtr, IntPtr, int > AddOverlay;

		/// <summary>An overlay's handle.</summary>
		public delegate* unmanaged< int, void > RemoveOverlay;

		/// <summary>A scene object (managed handle) and what it draws (<see cref="Mesh"/>), or null for nothing.</summary>
		public delegate* unmanaged< int, Mesh*, void > SetMesh;
	}

	/// <summary>
	/// <c>ToolSceneMesh_t</c>: a native mesh object's CPU data, valid during the call. Field offsets are into each vertex,
	/// -1 for a field it doesn't have.
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct Mesh
	{
		public IntPtr Vertices;
		public IntPtr Indices;
		public int VertexCount;
		public int VertexSize;
		public int IndexCount;
		public int IndexSize;
		public int VertsPerPrimitive;
		public int Position;
		public int Normal;
		public int Tangent;
		public int TangentSize;
		public int TexCoord;
		public int TexCoordSize;
		public int Color;

		/// <summary>A new <c>HMaterialStrongCopyable</c>, which is ours to take (<see cref="Material.FromNative"/>).</summary>
		public IntPtr Material;

		/// <summary>The object's own <c>CRenderAttributes</c>, alive as long as it is.</summary>
		public IntPtr Attributes;
	}

	static Table* table;

	/// <summary>Mesh hand-overs so far: all, those with nothing to draw, and those for an object with no managed twin (checks).</summary>
	internal static int MeshCalls, MeshesCleared, MeshesMissed;

	/// <summary>The overlays native has added, by world.</summary>
	internal static OverlayRegistry Overlays { get; } = new();

	/// <summary>
	/// The table (<c>GetToolSceneHost</c>): made the first time native asks, and kept for the process, as native modules keep
	/// its address.
	/// </summary>
	internal static Table* Get()
	{
		if ( table is null )
		{
			var made = (Table*)NativeMemory.AllocZeroed( (nuint)sizeof( Table ) );
			made->Version = Table.CurrentVersion;
			made->AddOverlay = &AddOverlay;
			made->RemoveOverlay = &RemoveOverlay;
			made->SetMesh = &SetMesh;
			table = made;
		}

		return table;
	}

	[UnmanagedCallersOnly]
	static int AddOverlay( int world, IntPtr overlay, IntPtr geometry, IntPtr text )
	{
		try
		{
			var sceneWorld = Sandbox.HandleIndex.Get<SceneWorld>( world );
			if ( sceneWorld is null ) return 0;

			return Overlays.Add( sceneWorld, overlay, geometry, text );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene overlay: {e.Message}" );
			return 0;
		}
	}

	[UnmanagedCallersOnly]
	static void SetMesh( int sceneObject, Mesh* mesh )
	{
		try
		{
			// Take the material whatever happens: native made a strong handle for us
			var material = mesh is null || mesh->Material == IntPtr.Zero ? null : Material.FromNative( mesh->Material );
			MeshCalls++;
			if ( mesh is null ) MeshesCleared++;
			var target = Sandbox.HandleIndex.Get<SceneObject>( sceneObject );
			if ( target is null )
			{
				MeshesMissed++;
				return;
			}

			ToolMeshes.Set( target, mesh is null ? null : ToolMeshes.Read( mesh, material ) );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene mesh: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static void RemoveOverlay( int handle )
	{
		try
		{
			Overlays.Remove( handle );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene overlay: {e.Message}" );
		}
	}
}

/// <summary>
/// Native tool overlays by world, in the order they were added. Removing one leaves a gap that the world's next look-up
/// closes, so a tool tearing down thousands of vertex lists at once doesn't shift its list each time.
/// </summary>
internal sealed unsafe class OverlayRegistry
{
	/// <summary>A native overlay and its pulls.</summary>
	internal sealed class Overlay
	{
		public int Handle;
		public IntPtr Native;
		public delegate* unmanaged< IntPtr, int, ToolSceneViews.Geometry*, ToolSceneViews.ToolVertex*, int, int > Geometry;
		public delegate* unmanaged< IntPtr, ToolSceneViews.Text*, int > Text;
		public bool Removed;
	}

	sealed class WorldOverlays
	{
		public readonly List<Overlay> Items = new();
		public int Removed;
	}

	readonly Dictionary<int, (object World, Overlay Overlay)> handles = new();
	readonly Dictionary<object, WorldOverlays> worlds = new();
	int lastHandle;

	/// <summary>Held while adding, removing or walking a world's overlays.</summary>
	public object Lock { get; } = new();

	/// <summary>How many overlays there are in all worlds.</summary>
	public int Count
	{
		get
		{
			lock ( Lock ) return handles.Count;
		}
	}

	/// <summary>Keep <paramref name="native"/> in <paramref name="world"/>; its handle, never 0.</summary>
	public int Add( object world, IntPtr native, IntPtr geometry, IntPtr text )
	{
		ArgumentNullException.ThrowIfNull( world );

		lock ( Lock )
		{
			if ( ++lastHandle <= 0 ) lastHandle = 1;
			var overlay = new Overlay
			{
				Handle = lastHandle,
				Native = native,
				Geometry = (delegate* unmanaged< IntPtr, int, ToolSceneViews.Geometry*, ToolSceneViews.ToolVertex*, int, int >)geometry,
				Text = (delegate* unmanaged< IntPtr, ToolSceneViews.Text*, int >)text,
			};

			if ( !worlds.TryGetValue( world, out var list ) )
			{
				list = new WorldOverlays();
				worlds[world] = list;
			}

			list.Items.Add( overlay );
			handles[overlay.Handle] = (world, overlay);
			return overlay.Handle;
		}
	}

	/// <summary>Forget an overlay. False for a handle that isn't one (0, or removed already).</summary>
	public bool Remove( int handle )
	{
		lock ( Lock )
		{
			if ( !handles.Remove( handle, out var entry ) ) return false;

			entry.Overlay.Removed = true;
			var list = worlds[entry.World];
			list.Removed++;
			if ( list.Removed == list.Items.Count ) worlds.Remove( entry.World );
			return true;
		}
	}

	/// <summary>
	/// <paramref name="world"/>'s overlays in the order they were added; empty for none. Walk it holding <see cref="Lock"/>.
	/// </summary>
	public IReadOnlyList<Overlay> In( object world )
	{
		lock ( Lock )
		{
			if ( world is null || !worlds.TryGetValue( world, out var list ) ) return Array.Empty<Overlay>();

			if ( list.Removed > 0 )
			{
				list.Items.RemoveAll( x => x.Removed );
				list.Removed = 0;
			}

			return list.Items;
		}
	}
}
