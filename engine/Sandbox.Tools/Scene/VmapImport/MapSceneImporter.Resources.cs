using System;

namespace Editor.VmapImport;

static partial class MapSceneImporter
{
	/// <summary>
	/// Where the importer gets the resources a map names (materials, models, textures, sounds) and the map-compile flags
	/// on its materials. The default loads them through the engine's resource system; a test without one gives its own.
	/// </summary>
	internal class ResourceSource
	{
		public virtual Material Load( string path ) => Material.Load( path );
		public virtual int Int( Material material, string name, int fallback = 0 ) => material.Flags.GetInt( name, fallback );
		public virtual bool Bool( Material material, string name ) => material.Flags.GetBool( name );
		public virtual float Float( Material material, string name, float fallback = 0 ) => material.Flags.GetFloat( name, fallback );
		public virtual string Tags( Material material ) => material.native.GetStringAttribute( "mapbuilder.tags" );
		public virtual Surface Surface( Material material ) => material?.Surface;
		public virtual Vector2Int? TextureSize( Material material, string name )
			=> material.Attributes.GetTexture( name ) is { IsValid: true } texture ? new Vector2Int( texture.Width, texture.Height ) : null;

		/// <summary>A resource an entity names by path, as <see cref="MapLoader.ObjectEntry.GetResource{T}"/> loads it.</summary>
		public virtual Resource LoadResource( Type type, string path ) => Sandbox.Resource.Load( type, path );
		public virtual Texture LoadTexture( string path ) => Sandbox.Texture.Load( path );
		public virtual SoundEvent FindSound( string name ) => SoundEvent.Find( name );
		public virtual T LoadGameResource<T>( string path ) where T : GameResource => Sandbox.GameResource.Load<T>( path );
	}

	/// <summary>The resource <paramref name="key"/> names on <paramref name="data"/>, through <see cref="ResourceLookup"/>.</summary>
	static T LoadResource<T>( this MapLoader.ObjectEntry data, string key ) where T : Resource
		=> data.GetString( key ) is { } path && !string.IsNullOrWhiteSpace( path ) ? ResourceLookup.LoadResource( typeof( T ), path ) as T : null;

	internal static ResourceSource ResourceLookup { get; set; } = new();

	sealed partial class Conversion
	{
		readonly record struct MaterialSettings( bool NoDraw, bool NonSolid, bool ShadowsOnly, bool NoShadows, Surface Surface, string CollisionTags );
		readonly Dictionary<Material, MaterialSettings> _materialSettings = new();

		MaterialSettings SettingsFor( Material material )
		{
			if ( material is null ) return default;
			if ( _materialSettings.TryGetValue( material, out var settings ) ) return settings;
			int Flag( string name ) => ResourceLookup.Int( material, name );
			var tags = ResourceLookup.Tags( material );
			settings = new( Flag( "mapbuilder.nodraw" ) != 0, Flag( "mapbuilder.nonsolid" ) != 0,
				Flag( "mapbuilder.blocklight" ) != 0 || Flag( "ShadowsOnly" ) != 0,
				Flag( "DoNotCastShadows" ) != 0, ResourceLookup.Surface( material ), string.IsNullOrWhiteSpace( tags ) ? null : tags );
			_materialSettings.Add( material, settings );
			return settings;
		}

		// Hammer applies these flags per material. Scene meshes apply them per component.
		// Keep the original mesh intact unless its faces require different settings.
		public IReadOnlyList<SceneMeshData> SplitByMaterialSettings( IReadOnlyList<SceneMeshData> meshes )
		{
			List<SceneMeshData> result = null;
			for ( int i = 0; i < meshes.Count; i++ )
			{
				var part = meshes[i];
				var mesh = part.Mesh;
				// Triangle meshes carry a surface per triangle. Other collision modes use the collider surface.
				bool useSurface = part.CollisionSurface is null && part.Physics is SceneMeshPhysics.Sphere or SceneMeshPhysics.Capsule
					or SceneMeshPhysics.SingleHull or SceneMeshPhysics.MultipleHulls or SceneMeshPhysics.ConvexDecomposition;
				MaterialSettings FaceSettings( Material material )
				{
					var settings = SettingsFor( material );
					if ( settings.NonSolid || part.Physics == SceneMeshPhysics.None )
						return settings with { Surface = null, CollisionTags = null };
					return useSurface ? settings : settings with { Surface = null };
				}

				MaterialSettings? first = null;
				HashSet<MaterialSettings> groups = null;
				foreach ( var face in mesh.FaceHandles )
				{
					var settings = FaceSettings( mesh.GetFaceMaterial( face ) );
					first ??= settings;
					if ( settings == first ) continue;
					groups ??= [first.Value];
					groups.Add( settings );
				}

				if ( first.GetValueOrDefault() == default && groups is null )
				{
					result?.Add( part );
					continue;
				}
				result ??= meshes.Take( i ).ToList();
				if ( groups is null ) Add( mesh, first.Value );
				else
				{
					foreach ( var group in groups )
					{
						var subset = new PolygonMesh();
						subset.MergeMesh( mesh, Transform.Zero, out _, out _, out var faces );
						subset.RemoveFaces( faces.Where( p => FaceSettings( mesh.GetFaceMaterial( p.Key ) ) != group ).Select( p => p.Value ).ToArray() );
						subset.SetSmoothingAngle( part.Smoothing );
						Add( subset, group );
					}
				}

				void Add( PolygonMesh surface, MaterialSettings settings ) => result.Add( part with
				{
					Mesh = surface,
					Tags = settings.CollisionTags is null ? part.Tags : $"{part.Tags} {settings.CollisionTags}",
					CollisionSurface = part.CollisionSurface ?? settings.Surface,
					Physics = settings.NonSolid ? SceneMeshPhysics.None : part.Physics,
					HideInGame = part.HideInGame || settings.NoDraw && !settings.ShadowsOnly,
					ShadowsOnly = settings.ShadowsOnly && part.Shadows && !settings.NoShadows,
					Shadows = part.Shadows && !settings.NoShadows
				} );
			}
			return result ?? meshes;
		}
	}
}
