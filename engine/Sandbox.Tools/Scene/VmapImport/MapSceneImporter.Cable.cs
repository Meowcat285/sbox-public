using System;
using System.Globalization;

namespace Editor.VmapImport;

static partial class MapSceneImporter
{
	// Hammer only builds particle-rope collision when both entity keys opt into it.
	internal static bool HasParticleRopeCollision( Element keys )
	{
		return HammerInteger( keys.Get<string>( "static_collision", null ), 0 ) > 0
			&& float.TryParse( keys.Get( "radius", "" ), CultureInfo.InvariantCulture, out var radius ) && radius > 0;
	}

	/// <summary>
	/// A cable_static, cable_dynamic or path_particle_rope: its path nodes as spline points and its tube's settings.
	/// Hammer never closes a cable, so the spline is open.
	/// </summary>
	static CableData ReadCable( Element cable, Transform transform )
	{
		var nodes = cable.SceneChildren.Where( n => n.ClassName == "CMapPathNode" ).ToArray();
		var keys = cable.Get<Element>( "entity_properties", null );
		var classname = keys?.Get( "classname", "" );
		bool particleRope = classname == "path_particle_rope";
		int sides = cable.Get( "numSides", 8 );
		if ( nodes.Length < 2 || sides < 3 ) return null;
		// Hammer's Convert To Static Cables copies these four values from the rope's entity keys.
		float RopeValue( string key, float fallback ) => float.TryParse( keys.Get( key, "" ), CultureInfo.InvariantCulture, out var value ) ? value : fallback;
		float spacing = particleRope ? RopeValue( "particle_spacing", 16f ) : cable.Get( "tessellationSpacing", 16f );
		float radius = particleRope ? RopeValue( "radius", 16f ) : cable.Get( "radius", 16f );
		bool collision = particleRope ? HasParticleRopeCollision( keys ) : cable.Get( "collisionEnabled", true );
		var white = new Color32( 255, 255, 255, 255 );
		var tint = particleRope ? Color32.Parse( keys.Get( "color_tint", "" ) ) ?? white : cable.Get( "tintColor", white );
		if ( spacing <= 0 ) throw new System.IO.InvalidDataException( "Cable tessellation spacing must be positive." );

		string surface = particleRope ? keys.Get( "surface_properties", "" ) : null;
		return new CableData(
			ReadPathPoints( cable, nodes, transform.WithScale( 1 ) ),
			radius, sides, spacing,
			ResourceLookup.Load( cable.Get( "materialName", "materials/default/white.vmat" ) ),
			tint, collision, string.IsNullOrEmpty( surface ) ? null : Surface.FindByName( surface ), keys?.Get( "tags", "" ),
			classname != "cable_dynamic",
			cable.Get( "textureOrientation", 0 ) == 0, cable.Get( "textureScale", 0.25f ),
			cable.Get( "textureRepeatsCircumference", 1f ), cable.Get( "textureOffsetAlongPath", 0f ), cable.Get( "textureOffsetCircumference", 0f ) );
	}

	/// <summary>
	/// A spline on <paramref name="target"/> with a <see cref="CableComponent"/> following it, its mesh built now.
	/// </summary>
	static int ConvertCable( GameObject target, CableData data )
	{
		// The points are in the cable's unscaled frame: Hammer doesn't scale the tube.
		target.LocalScale = 1;
		if ( data.Static ) target.IsStatic = true;
		var spline = target.Components.Create<SplineComponent>();
		foreach ( var point in data.Points ) spline.Spline.AddPoint( point );

		var mesh = target.Components.Create<MeshComponent>();
		mesh.Color = data.Tint;
		mesh.Collision = data.Collision ? MeshComponent.CollisionType.Mesh : MeshComponent.CollisionType.None;
		mesh.Surface = data.CollisionSurface;
		foreach ( var range in (data.Tags ?? "").AsSpan().SplitAny( " \t\r\n,;/\\" ) )
			if ( range.Start.Value != range.End.Value ) target.Tags.Add( data.Tags[range] );

		var cable = target.Components.Create<CableComponent>();
		cable.Spline = spline;
		cable.Size = data.Radius;
		cable.Subdivisions = data.Sides;
		cable.SplineSpacing = data.Spacing;
		cable.CapEnds = false;
		cable.Material = data.Material;
		cable.TextureOrientation = data.HorizontalTexture ? CableComponent.CableTextureOrientation.Horizontal : CableComponent.CableTextureOrientation.Vertical;
		cable.TextureScale = data.TextureScale;
		cable.TextureRepeatsCircumference = data.TextureRepeats;
		cable.TextureOffsetAlongPath = data.TextureOffsetAlong;
		cable.TextureOffsetCircumference = data.TextureOffsetAround;
		cable.Rebuild();
		return 1;
	}

	/// <summary>
	/// Hammer's tessellation of a cable: per segment, at least four samples and one per spacing, by curve parameter.
	/// </summary>
	internal static List<Vector3> HammerCableSamples( Spline.Point[] points, float spacing )
	{
		var result = new List<Vector3>();
		for ( int i = 0; i < points.Length - 1; i++ )
		{
			var segment = new PathSegment( points[i], points[i + 1] );
			int count = Math.Max( 4, (int)MathF.Ceiling( segment.Length() / spacing ) );
			for ( int j = 0; j < (i + 2 == points.Length ? count : count - 1); j++ ) result.Add( segment.Point( (float)j / (count - 1) ) );
		}
		return result;
	}
}
