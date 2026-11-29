using System;
using System.Text.Json.Nodes;

namespace Editor.VmapImport;

static partial class MapSceneImporter
{
	internal enum SceneMeshPhysics { None, Default, SingleHull, MultipleHulls, Mesh, Sphere, Capsule, ConvexDecomposition }
	internal readonly record struct TileCornerPaint( System.Numerics.Vector4 Tint, System.Numerics.Vector4 Blend );
	internal sealed record SceneMeshData( PolygonMesh Mesh, float Smoothing, SceneMeshPhysics Physics, Color Tint, bool Shadows, string Tags,
		bool HideInGame = false, bool ShadowsOnly = false, bool EditorOnly = false, int RenderOrder = 0, bool DisabledInLowQuality = false,
		bool DisableHeightDisplacement = false, bool TransitionBlending = false, bool IndexedSecondaryBlend = false,
		Dictionary<HalfEdgeMesh.HalfEdgeHandle, TileCornerPaint> SourcePaint = null, string[] TileMaterialPaths = null, float CollisionError = 0, Surface CollisionSurface = null );

	internal enum NodeKind { World, Instance, GameObject, Entity, GroupOrMesh, Other }

	/// <summary>
	/// A Hammer cable or particle rope: its path as spline points in the node's unscaled frame, and the tube around it.
	/// </summary>
	internal sealed record CableData( Spline.Point[] Points, float Radius, int Sides, float Spacing, Material Material, Color Tint,
		bool Collision, Surface CollisionSurface, string Tags, bool Static, bool HorizontalTexture, float TextureScale,
		float TextureRepeats, float TextureOffsetAlong, float TextureOffsetAround );

	// A VMAP can reference the same node from its tree and from multiple instance placements.
	internal sealed class SourceNode
	{
		public string Name, TypeString, TargetMapPath, ImportWarning;
		public string PrefabTargetName;
		public bool FixupEntityNames, StaticWorldMesh, CulledProp;
		// Placed by Hammer's asset spray tool (isProceduralEntity).
		public bool Sprayed;
		public int NodeId;
		public float GlassMass;
		public (string Map, string Path, float Opacity)? ImagePlane;
		public IReadOnlyDictionary<string, string> TileMaterials;
		public Dictionary<string, Transform> BonePose;
		public NodeKind Kind;
		public bool HiddenWorldLayer, ProxyOrientUp, EditorOnly, ForceHidden, SelectionHidden;
		public bool Hidden => ForceHidden || SelectionHidden;
		public Transform Transform;
		public SourceNode[] Children;
		public SourceNode Target;
		public Element Overlay;
		/// <summary>A tile or tile set's Hammer data.</summary>
		public Element TileElement;
		/// <summary>A tile mesh's painted faces, one per tile placed among its children.</summary>
		public List<TileFaceRecord> TileFaces;
		/// <summary>A tile mesh whose faces all lie under tiles that hide them.</summary>
		public bool TileMeshHidden;
		public Element[] Connections;
		public SourceNode SkyboxWorld;
		public bool IsSkyboxWorld;
		public Func<string, SourceNode> ResolveSkyboxOverride;
		public string SkyboxPath;
		public JsonObject PostProcessing;
		public bool OwnsTarget => Target is not null && TypeString != "CMapProxyInstance";
		public List<SourceNode> ProjectedOverlays;
		public Dictionary<string, string> VariableOverrides, EntityKeys;
		public (string Name, string Key)[] VariableBindings;
		public Element[] ChoiceGroups;
		public List<(string Name, HashSet<SourceNode> Members)> SelectionSets;
		public Guid ObjectId;
		public MapLoader.ObjectEntry Entity;
		public IReadOnlyList<SceneMeshData> Meshes;
		public CableData Cable;
		public IEnumerable<JsonObject> EmbeddedObjects = [];

		public SourceNode ShallowCopy() => (SourceNode)MemberwiseClone();
	}
}
