using System;

namespace Editor;

/// <summary>
/// Decals and conforming overlays laid on a surface: the scene editor's decal tool places and edits both through this.
/// Both use one frame: the object's origin sits on the surface, its forward axis points into it, its left and up axes
/// are the texture's width and height, and the projection reaches half its depth to either side of the origin.
/// A conforming overlay is a <see cref="MeshComponent"/> whose mesh is a flat guide (polygons with texture coordinates)
/// projected onto the meshes and models under it, like Hammer's static overlays. Its guide is read back from the mesh,
/// so overlays the .vmap importer made edit the same way as new ones.
/// </summary>
public static class SurfaceOverlay
{
	/// <summary>
	/// The tag on conforming overlays.
	/// </summary>
	public const string Tag = "overlay";

	/// <summary>
	/// Overlay projection depth when nothing says otherwise.
	/// </summary>
	public const float DefaultDepth = 16;

	/// <summary>
	/// The rotation of something lying on a surface with this normal: forward into the surface, up along world up on
	/// walls and along world forward on floors and ceilings, then turned <paramref name="roll"/> degrees about the normal.
	/// </summary>
	public static Rotation Orient( Vector3 normal, float roll = 0 )
	{
		normal = normal.Normal;
		var up = MathF.Abs( normal.z ) > 0.7f ? Vector3.Forward : Vector3.Up;
		return Rotation.LookAt( -normal, up ) * Rotation.FromRoll( roll );
	}

	/// <summary>
	/// How far a rotation is turned about its forward axis from <see cref="Orient"/> on the same surface, in degrees.
	/// </summary>
	public static float RollOf( Rotation rotation )
	{
		var basis = Orient( -rotation.Forward );
		var axis = rotation.Forward;
		var from = basis.Up;
		var to = rotation.Up;
		return MathF.Atan2( axis.Dot( from.Cross( to ) ), from.Dot( to ) ).RadianToDegree();
	}

	/// <summary>
	/// Whether this object is a conforming overlay: tagged as one, or a collisionless mesh whose materials are all
	/// overlay materials (what the .vmap importer makes from static overlays).
	/// </summary>
	public static bool IsOverlay( GameObject go )
	{
		if ( !go.IsValid() || go.Components.Get<MeshComponent>() is not { Mesh: not null } mesh ) return false;
		if ( go.Tags.Has( Tag ) ) return true;
		if ( mesh.Collision != MeshComponent.CollisionType.None ) return false;
		bool any = false;
		foreach ( var face in mesh.Mesh.FaceHandles )
		{
			if ( mesh.Mesh.GetFaceMaterial( face ) is not { } material || material.Flags.GetInt( "overlay" ) == 0 ) return false;
			any = true;
		}
		return any;
	}

	/// <summary>
	/// The world size, rotation and depth a decal draws with (its first definition's size times its own).
	/// </summary>
	public static (Vector2 Size, float Rotation, float Depth) ReadDecal( Decal decal )
	{
		var definition = decal.Decals?.FirstOrDefault();
		var scale = decal.Scale.IsConstant ? decal.Scale.ConstantValue : 1;
		var size = decal.Size * new Vector2( definition?.Width ?? 1, definition?.Height ?? 1 ) * scale;
		var rotation = decal.Rotation.IsConstant ? decal.Rotation.ConstantValue : 0;
		return (size, rotation, decal.Depth);
	}

	/// <summary>
	/// Make a decal draw at this world size, rotation and depth. Rotation and scale become constants.
	/// </summary>
	public static void WriteDecal( Decal decal, Vector2 size, float rotation, float depth )
	{
		var definition = decal.Decals?.FirstOrDefault();
		decal.Scale = 1f;
		decal.Size = new Vector2( size.x / MathF.Max( definition?.Width ?? 1, 0.001f ), size.y / MathF.Max( definition?.Height ?? 1, 0.001f ) );
		decal.Rotation = rotation;
		decal.Depth = MathF.Max( depth, 0.01f );
	}

	/// <summary>
	/// Make a conforming overlay of <paramref name="material"/> at <paramref name="frame"/> (see <see cref="Orient"/>),
	/// <paramref name="size"/> wide and high, the texture filling it once, projected onto the scene's surfaces.
	/// </summary>
	public static GameObject CreateOverlay( Scene scene, Material material, Transform frame, Vector2 size, float depth = DefaultDepth )
	{
		var go = new GameObject( scene, true, $"Overlay {material?.ResourceName ?? "default"}" );
		go.Tags.Add( Tag );
		var guide = OverlayGuide.Rectangle( material, size );
		var mesh = go.Components.Create<MeshComponent>();
		mesh.Collision = MeshComponent.CollisionType.None;
		mesh.RenderType = ModelRenderer.ShadowRenderType.Off;
		Apply( mesh, guide, frame, depth );
		return go;
	}

	/// <summary>
	/// The frame an overlay is edited in: its object's transform when that already follows the convention (forward into
	/// the surface, unit scale), otherwise one made from its mesh's average normal and centre, keeping its roll.
	/// </summary>
	public static Transform FrameOf( MeshComponent overlay ) => FrameOf( overlay.Mesh, overlay.WorldTransform );

	/// <summary>
	/// The frame an overlay mesh placed at <paramref name="world"/> is edited in (see <see cref="FrameOf(MeshComponent)"/>).
	/// </summary>
	public static Transform FrameOf( PolygonMesh mesh, Transform world )
	{
		// The overlay's plane is the surface carrying most of it: one that wraps over an edge, or onto something crossing
		// it, also lies on other planes, and averaging them in would tilt the frame
		var planes = new List<(Vector3 Normal, float Area)>();
		var centre = Vector3.Zero;
		float area = 0;
		foreach ( var (a, b, c) in Triangles( mesh, world ) )
		{
			var cross = (b - a).Cross( c - a );
			float w = cross.Length;
			if ( w < 1e-8f ) continue;
			centre += (a + b + c) / 3 * w;
			area += w;
			var n = cross / w;
			int plane = planes.FindIndex( p => p.Normal.Dot( n ) > 0.9998f );
			if ( plane < 0 ) planes.Add( (n, w) );
			else planes[plane] = (planes[plane].Normal, planes[plane].Area + w);
		}
		if ( area <= 1e-6f ) return world.WithScale( 1 );
		var normal = planes.MaxBy( p => p.Area ).Normal;
		// An object already facing into one of its main surfaces (the tool's, or an earlier edit's) keeps its frame
		var own = planes.FindIndex( p => world.Rotation.Forward.Dot( -p.Normal ) > 0.9998f && p.Area >= area * 0.25f );
		if ( own >= 0 ) normal = planes[own].Normal;
		Rotation rotation;
		if ( world.Rotation.Forward.Dot( -normal ) > 0.9998f ) rotation = world.Rotation;
		else
		{
			var basis = Orient( normal );
			var up = world.Rotation.Up - normal * world.Rotation.Up.Dot( normal );
			float roll = up.Length < 0.01f ? 0 : MathF.Atan2( basis.Forward.Dot( basis.Up.Cross( up.Normal ) ), basis.Up.Dot( up.Normal ) ).RadianToDegree();
			rotation = Orient( normal, roll );
		}
		// Centre the frame on the overlay's extent in its plane, so its size handles sit on its edges.
		var frame = new Transform( centre / area, rotation );
		var min = new Vector2( float.MaxValue );
		var max = new Vector2( float.MinValue );
		foreach ( var (a, b, c) in Triangles( mesh, world ) )
		{
			foreach ( var p in (ReadOnlySpan<Vector3>)[a, b, c] )
			{
				var local = frame.PointToLocal( p );
				min = Vector2.Min( min, new Vector2( local.y, local.z ) );
				max = Vector2.Max( max, new Vector2( local.y, local.z ) );
			}
		}
		var mid = (min + max) * 0.5f;
		frame.Position = frame.PointToWorld( new Vector3( 0, mid.x, mid.y ) );
		// Already in the convention: keep the object's own transform, so selecting it changes nothing.
		if ( frame.Position.AlmostEqual( world.Position, 0.01f ) && rotation == world.Rotation && world.Scale.AlmostEqual( Vector3.One, 0.0001f ) ) return world;
		return frame;
	}

	/// <summary>
	/// The depth an overlay needs to keep the surface it lies on: twice its mesh's reach from its frame, plus a margin.
	/// </summary>
	public static float DepthOf( MeshComponent overlay, Transform frame )
	{
		float reach = 0;
		foreach ( var (a, b, c) in Triangles( overlay.Mesh, overlay.WorldTransform ) )
			reach = MathF.Max( reach, MathF.Max( MathF.Abs( frame.PointToLocal( a ).x ), MathF.Max( MathF.Abs( frame.PointToLocal( b ).x ), MathF.Abs( frame.PointToLocal( c ).x ) ) ) );
		return MathF.Max( DefaultDepth, MathF.Ceiling( reach * 2 + 4 ) );
	}

	/// <summary>
	/// An overlay's guide, read back from its mesh in <paramref name="frame"/>.
	/// </summary>
	internal static OverlayGuide ReadGuide( MeshComponent overlay, Transform frame ) => OverlayGuide.Read( overlay.Mesh, overlay.WorldTransform, frame );

	/// <summary>
	/// Move, turn, resize or deepen an overlay: its guide, scaled by <paramref name="scale"/> about the frame's origin, is
	/// projected again at <paramref name="frame"/> onto what is under it there. Children keep their world transforms.
	/// Returns false (and changes nothing) when the overlay has no guide to read.
	/// </summary>
	public static bool Edit( MeshComponent overlay, Transform frame, Vector2 scale, float depth ) =>
		Edit( overlay, overlay.Mesh, overlay.WorldTransform, frame, scale, depth );

	/// <summary>
	/// As <see cref="Edit(MeshComponent, Transform, Vector2, float)"/>, reading the guide from <paramref name="source"/>
	/// placed at <paramref name="sourceWorld"/> (the overlay as it was when a drag began) instead of its current mesh.
	/// </summary>
	public static bool Edit( MeshComponent overlay, PolygonMesh source, Transform sourceWorld, Transform frame, Vector2 scale, float depth )
	{
		var guide = OverlayGuide.Read( source, sourceWorld, FrameOf( source, sourceWorld ) );
		if ( guide.Faces.Count == 0 ) return false;
		Apply( overlay, guide.Scaled( scale ), frame, depth );
		return true;
	}

	/// <summary>
	/// The overlay's guide size in its frame (the bounds of its guide polygons).
	/// </summary>
	public static Vector2 SizeOf( MeshComponent overlay )
	{
		var guide = ReadGuide( overlay, FrameOf( overlay ) );
		return guide.Bounds.Size;
	}

	/// <summary>
	/// Whether the overlay covers this world point: it lies within <paramref name="tolerance"/> of one of its triangles.
	/// </summary>
	public static bool Covers( MeshComponent overlay, Vector3 point, float tolerance = 1 )
	{
		if ( overlay?.Mesh is null || !overlay.Mesh.CalculateBounds( overlay.WorldTransform ).Grow( tolerance ).Contains( point ) ) return false;
		foreach ( var (a, b, c) in Triangles( overlay.Mesh, overlay.WorldTransform ) )
		{
			var n = (b - a).Cross( c - a );
			if ( n.LengthSquared < 1e-12f ) continue;
			var plane = new Plane( a, n.Normal );
			if ( MathF.Abs( plane.GetDistance( point ) ) > tolerance ) continue;
			var p = plane.SnapToPlane( point );
			if ( (b - a).Cross( p - a ).Dot( n ) >= 0 && (c - b).Cross( p - b ).Dot( n ) >= 0 && (a - c).Cross( p - c ).Dot( n ) >= 0 ) return true;
		}
		return false;
	}

	internal static void Apply( MeshComponent overlay, OverlayGuide guide, Transform frame, float depth )
	{
		frame = frame.WithScale( 1 );
		var go = overlay.GameObject;
		var children = go.Children.Select( x => (x, x.WorldTransform) ).ToArray();
		var receivers = Receivers( overlay.Scene, guide.WorldBounds( frame, depth ), go );
		var mesh = guide.Project( frame, depth, receivers );
		go.WorldTransform = frame;
		foreach ( var (child, transform) in children ) child.WorldTransform = transform;
		overlay.Mesh = mesh;
		if ( !go.Tags.Has( Tag ) ) go.Tags.Add( Tag );
	}

	internal static IEnumerable<(Vector3, Vector3, Vector3)> Triangles( PolygonMesh mesh, Transform transform )
	{
		if ( mesh is null ) yield break;
		foreach ( var face in mesh.FaceHandles )
		{
			if ( !mesh.GetFaceVerticesConnectedToFace( face, out var edges ) || edges.Length < 3 ) continue;
			var points = new Vector3[edges.Length];
			for ( int i = 0; i < edges.Length; i++ ) points[i] = transform.PointToWorld( mesh.GetVertexPosition( edges[i].Vertex ) );
			var indices = PolygonTriangulation.TriangulateFace( points );
			for ( int i = 0; i + 2 < indices.Length; i += 3 ) yield return (points[indices[i]], points[indices[i + 1]], points[indices[i + 2]]);
		}
	}

	/// <summary>
	/// The surface triangles in world space an overlay inside <paramref name="bounds"/> projects onto: enabled meshes
	/// (not tool materials, overlays or meshes hidden in game) and models that aren't simulated.
	/// </summary>
	internal static List<OverlayTriangle> Receivers( Scene scene, BBox bounds, GameObject exclude )
	{
		var result = new List<OverlayTriangle>();
		if ( scene is null ) return result;
		bool Excluded( GameObject go ) => exclude.IsValid() && go.IsAncestor( exclude );

		foreach ( var component in scene.GetAllComponents<MeshComponent>() )
		{
			if ( !component.Active || component.Mesh is null || component.HideInGame || Excluded( component.GameObject ) || IsOverlay( component.GameObject ) ) continue;
			var mesh = component.Mesh;
			var transform = component.WorldTransform;
			if ( !mesh.CalculateBounds( transform ).Overlaps( bounds ) ) continue;
			foreach ( var face in mesh.FaceHandles )
			{
				if ( mesh.GetFaceMaterial( face ) is { } material && (material.Flags.GetInt( "tools.toolsmaterial" ) != 0 || material.Flags.GetInt( "mapbuilder.nonsolid" ) != 0) ) continue;
				if ( !mesh.GetFaceVerticesConnectedToFace( face, out var edges ) || edges.Length < 3 ) continue;
				var points = new Vector3[edges.Length];
				var faceBounds = default( BBox );
				for ( int i = 0; i < edges.Length; i++ )
				{
					points[i] = transform.PointToWorld( mesh.GetVertexPosition( edges[i].Vertex ) );
					faceBounds = i == 0 ? new BBox( points[i], points[i] ) : faceBounds.AddPoint( points[i] );
				}
				if ( !faceBounds.Overlaps( bounds ) ) continue;
				var indices = PolygonTriangulation.TriangulateFace( points );
				for ( int i = 0; i + 2 < indices.Length; i += 3 )
					result.Add( new( points[indices[i]], points[indices[i + 1]], points[indices[i + 2]] ) );
			}
		}

		foreach ( var renderer in scene.GetAllComponents<ModelRenderer>() )
		{
			if ( renderer is SkinnedModelRenderer || !renderer.Active || Excluded( renderer.GameObject ) ) continue;
			if ( renderer.Model is not { IsError: false } model || renderer.GameObject.Components.Get<Rigidbody>() is { Enabled: true } ) continue;
			var transform = renderer.WorldTransform;
			if ( !model.Bounds.Transform( transform ).Overlaps( bounds ) ) continue;
			var meshes = model.MeshInfo.Meshes;
			ulong mask = renderer.BodyGroups;
			for ( int m = 0; m < meshes.Length; m++ )
			{
				if ( meshes.Length > 1 && ((meshes[m].LodMask & 1) == 0 || (meshes[m].MeshGroupMask & mask) == 0) ) continue;
				for ( int d = 0; d < meshes[m].DrawCalls.Length; d++ )
				{
					if ( !model.TryReadDrawCall( m, d, out var vertices, out var indices, out _ ) ) continue;
					for ( int j = 0; j + 2 < indices.Length; j += 3 )
					{
						var tri = new OverlayTriangle( transform.PointToWorld( vertices[indices[j]].Position ), transform.PointToWorld( vertices[indices[j + 1]].Position ),
							transform.PointToWorld( vertices[indices[j + 2]].Position ) );
						if ( bounds.Overlaps( new BBox( tri.A, tri.A ).AddPoint( tri.B ).AddPoint( tri.C ) ) ) result.Add( tri );
					}
				}
			}
		}
		return result;
	}
}

internal readonly record struct OverlayTriangle( Vector3 A, Vector3 B, Vector3 C )
{
	public Vector3 Normal => (B - A).Cross( C - A ).Normal;
}

/// <summary>
/// A conforming overlay's flat guide: convex polygons in its frame's plane (left, up), each with a material and an
/// affine texture mapping, as Hammer's overlay guide faces.
/// </summary>
internal sealed class OverlayGuide
{
	public sealed class Face
	{
		public Vector2[] Polygon;
		public Material Material;
		// Texture coordinate = (U.x * p.x + U.y * p.y + U.z, V.x * p.x + V.y * p.y + V.z)
		public Vector3 U, V;

		public Vector2 TextureCoord( Vector2 p ) => new( U.x * p.x + U.y * p.y + U.z, V.x * p.x + V.y * p.y + V.z );
	}

	public readonly List<Face> Faces = [];

	public BBox2 Bounds
	{
		get
		{
			var min = new Vector2( float.MaxValue );
			var max = new Vector2( float.MinValue );
			foreach ( var face in Faces )
				foreach ( var p in face.Polygon ) { min = Vector2.Min( min, p ); max = Vector2.Max( max, p ); }
			return Faces.Count == 0 ? default : new BBox2( min, max );
		}
	}

	public readonly record struct BBox2( Vector2 Mins, Vector2 Maxs )
	{
		public Vector2 Size => Maxs - Mins;
	}

	/// <summary>
	/// One face filling <paramref name="size"/> around the origin, the texture once across it (u along -left, v down).
	/// </summary>
	public static OverlayGuide Rectangle( Material material, Vector2 size )
	{
		var guide = new OverlayGuide();
		float w = MathF.Max( size.x, 0.01f ) * 0.5f, h = MathF.Max( size.y, 0.01f ) * 0.5f;
		guide.Faces.Add( new Face
		{
			Polygon = [new( w, h ), new( -w, h ), new( -w, -h ), new( w, -h )],
			Material = material,
			// p.x is along the frame's left: the texture's u runs from left (x = w) to right (x = -w), v from top to bottom.
			U = new( -0.5f / w, 0, 0.5f ),
			V = new( 0, -0.5f / h, 0.5f ),
		} );
		return guide;
	}

	public OverlayGuide Scaled( Vector2 scale )
	{
		if ( scale.AlmostEqual( Vector2.One, 1e-6f ) ) return this;
		var result = new OverlayGuide();
		foreach ( var face in Faces )
		{
			result.Faces.Add( new Face
			{
				Polygon = face.Polygon.Select( p => p * scale ).ToArray(),
				Material = face.Material,
				U = new( face.U.x / scale.x, face.U.y / scale.y, face.U.z ),
				V = new( face.V.x / scale.x, face.V.y / scale.y, face.V.z ),
			} );
		}
		return result;
	}

	public BBox WorldBounds( Transform frame, float depth )
	{
		var b = Bounds;
		var half = MathF.Max( depth, 0.01f ) * 0.5f;
		var box = new BBox( new Vector3( -half, b.Mins.x, b.Mins.y ), new Vector3( half, b.Maxs.x, b.Maxs.y ) );
		return box.Transform( frame ).Grow( 1 );
	}

	static Vector2 Plane( Vector3 local ) => new( local.y, local.z );

	/// <summary>
	/// Read a guide back from a projected overlay mesh: its triangles flattened onto the frame's plane, merged back into
	/// one convex polygon per texture mapping where they tile one (so editing again doesn't keep splitting faces), and
	/// kept as triangles where they don't. Triangles facing away from the frame are left out.
	/// </summary>
	public static OverlayGuide Read( PolygonMesh mesh, Transform meshWorld, Transform frame )
	{
		var guide = new OverlayGuide();
		if ( mesh is null ) return guide;

		var groups = new List<(Material Material, Face Map, List<Vector2> Points, float Area, List<Face> Triangles)>();
		foreach ( var handle in mesh.FaceHandles )
		{
			if ( !mesh.GetFaceVerticesConnectedToFace( handle, out var edges ) || edges.Length < 3 ) continue;
			var material = mesh.GetFaceMaterial( handle );
			var world = new Vector3[edges.Length];
			for ( int i = 0; i < edges.Length; i++ ) world[i] = meshWorld.PointToWorld( mesh.GetVertexPosition( edges[i].Vertex ) );
			var indices = PolygonTriangulation.TriangulateFace( world );
			for ( int i = 0; i + 2 < indices.Length; i += 3 )
			{
				int a = indices[i], b = indices[i + 1], c = indices[i + 2];
				var la = frame.PointToLocal( world[a] );
				var lb = frame.PointToLocal( world[b] );
				var lc = frame.PointToLocal( world[c] );
				// Facing out of the surface is -forward (local -x).
				if ( (lb - la).Cross( lc - la ).x >= 0 ) continue;
				Vector2 pa = Plane( la ), pb = Plane( lb ), pc = Plane( lc );
				float area = Cross( pb - pa, pc - pa );
				if ( MathF.Abs( area ) < 1e-5f ) continue;
				var tri = Fit( pa, pb, pc, mesh.GetTextureCoord( edges[a] ), mesh.GetTextureCoord( edges[b] ), mesh.GetTextureCoord( edges[c] ), material );
				if ( tri is null ) continue;

				int group = groups.FindIndex( g => g.Material == material && Agrees( g.Map, tri ) );
				if ( group < 0 ) { groups.Add( (material, tri, [], 0, []) ); group = groups.Count - 1; }
				var entry = groups[group];
				entry.Points.AddRange( tri.Polygon );
				entry.Triangles.Add( tri );
				entry.Area += MathF.Abs( area ) * 0.5f;
				groups[group] = entry;
			}
		}

		foreach ( var (material, map, points, area, triangles) in groups )
		{
			var hull = Hull( points );
			float hullArea = MathF.Abs( PolygonArea( hull ) );
			// The triangles tile their hull (overlap from stacked surfaces only adds area): one face. Otherwise keep them.
			if ( hull.Length >= 3 && hullArea <= area * 1.02f + 0.01f )
				guide.Faces.Add( new Face { Polygon = hull, Material = material, U = map.U, V = map.V } );
			else
				guide.Faces.AddRange( triangles );
		}
		return guide;
	}

	static float Cross( Vector2 a, Vector2 b ) => a.x * b.y - a.y * b.x;

	static Face Fit( Vector2 a, Vector2 b, Vector2 c, Vector2 ta, Vector2 tb, Vector2 tc, Material material )
	{
		var e1 = b - a;
		var e2 = c - a;
		float det = Cross( e1, e2 );
		if ( MathF.Abs( det ) < 1e-8f ) return null;
		// Solve d(uv)/dp from the two edges.
		var d1 = tb - ta;
		var d2 = tc - ta;
		float ux = (d1.x * e2.y - d2.x * e1.y) / det, uy = (d2.x * e1.x - d1.x * e2.x) / det;
		float vx = (d1.y * e2.y - d2.y * e1.y) / det, vy = (d2.y * e1.x - d1.y * e2.x) / det;
		var polygon = det > 0 ? new[] { a, b, c } : new[] { a, c, b };
		return new Face
		{
			Polygon = polygon,
			Material = material,
			U = new( ux, uy, ta.x - ux * a.x - uy * a.y ),
			V = new( vx, vy, ta.y - vx * a.x - vy * a.y ),
		};
	}

	static bool Agrees( Face map, Face tri )
	{
		const float tolerance = 0.002f;
		foreach ( var p in tri.Polygon )
		{
			var expected = tri.TextureCoord( p );
			var predicted = map.TextureCoord( p );
			if ( (expected - predicted).Length > tolerance * MathF.Max( 1, expected.Length ) ) return false;
		}
		return true;
	}

	static float PolygonArea( Vector2[] polygon )
	{
		float area = 0;
		for ( int i = 0; i < polygon.Length; i++ ) area += Cross( polygon[i], polygon[(i + 1) % polygon.Length] );
		return area * 0.5f;
	}

	// Andrew's monotone chain, counter-clockwise, collinear points dropped.
	static Vector2[] Hull( List<Vector2> input )
	{
		// Clipping leaves near-duplicate points; merge them so no hull edge is too short to give a clip plane.
		var points = input.Select( p => new Vector2( MathF.Round( p.x * 256 ) / 256, MathF.Round( p.y * 256 ) / 256 ) ).Distinct().OrderBy( p => p.x ).ThenBy( p => p.y ).ToArray();
		if ( points.Length < 3 ) return points;
		var hull = new Vector2[points.Length * 2];
		int k = 0;
		for ( int i = 0; i < points.Length; i++ )
		{
			while ( k >= 2 && Cross( hull[k - 1] - hull[k - 2], points[i] - hull[k - 2] ) <= 1e-3f ) k--;
			hull[k++] = points[i];
		}
		for ( int i = points.Length - 2, lower = k + 1; i >= 0; i-- )
		{
			while ( k >= lower && Cross( hull[k - 1] - hull[k - 2], points[i] - hull[k - 2] ) <= 1e-3f ) k--;
			hull[k++] = points[i];
		}
		return hull[..(k - 1)];
	}

	/// <summary>
	/// Project the guide at <paramref name="frame"/> onto <paramref name="receivers"/> (world triangles): each guide face
	/// clips the triangles facing out of the surface to its outline and to half the depth either side of the frame's
	/// plane. The mesh is in the frame's space.
	/// </summary>
	public PolygonMesh Project( Transform frame, float depth, List<OverlayTriangle> receivers )
	{
		var mesh = new PolygonMesh();
		var normal = frame.Rotation.Backward;
		float half = MathF.Max( depth, 0.01f ) * 0.5f;
		var clipped = new List<OverlayTriangle>();
		var buffer = new List<OverlayTriangle>();
		foreach ( var face in Faces )
		{
			clipped.Clear();
			foreach ( var tri in receivers )
				if ( tri.Normal.Dot( normal ) > 0.00001f ) clipped.Add( tri );
			if ( clipped.Count == 0 ) continue;

			void Clip( Vector3 point, Vector3 plane )
			{
				ClipTriangles( clipped, buffer, point, plane );
				(clipped, buffer) = (buffer, clipped);
			}
			Clip( frame.Position + normal * half, normal );
			Clip( frame.Position - normal * half, -normal );
			var world = face.Polygon.Select( p => frame.PointToWorld( new Vector3( 0, p.x, p.y ) ) ).ToArray();
			var centre = world.Aggregate( Vector3.Zero, ( s, p ) => s + p ) / world.Length;
			var previous = world[^1];
			foreach ( var p in world )
			{
				if ( p.Distance( previous ) < 0.001f ) continue;
				var plane = normal.Cross( p - previous ).Normal;
				if ( plane.Dot( centre - previous ) > 0 ) plane = -plane;
				Clip( previous, plane );
				previous = p;
			}

			foreach ( var tri in clipped )
			{
				var a = frame.PointToLocal( tri.A );
				var b = frame.PointToLocal( tri.B );
				var c = frame.PointToLocal( tri.C );
				if ( (b - a).Cross( c - a ).LengthSquared < 1e-10f ) continue;
				var f = mesh.AddFace( mesh.AddVertex( a ), mesh.AddVertex( b ), mesh.AddVertex( c ) );
				mesh.SetFaceMaterial( f, face.Material );
				void Corner( HalfEdgeMesh.HalfEdgeHandle edge, Vector3 local )
				{
					mesh.SetTextureCoord( edge, face.TextureCoord( Plane( local ) ) );
					mesh.SetVertexColor( edge, Color.White );
				}
				Corner( f.Edge, a ); Corner( f.Edge.NextEdge, b ); Corner( f.Edge.NextEdge.NextEdge, c );
			}
		}
		mesh.SetSmoothingAngle( 0 );
		return mesh;
	}

	static void ClipTriangles( List<OverlayTriangle> input, List<OverlayTriangle> output, Vector3 origin, Vector3 normal )
	{
		output.Clear();
		normal = normal.Normal;
		float offset = -normal.Dot( origin );
		Span<Vector3> points = stackalloc Vector3[3];
		Span<Vector3> clipped = stackalloc Vector3[4];
		foreach ( var triangle in input )
		{
			points[0] = triangle.A;
			points[1] = triangle.B;
			points[2] = triangle.C;
			int count = 0;
			var previous = points[2];
			float from = previous.Dot( normal ) + offset;
			foreach ( var point in points )
			{
				float to = point.Dot( normal ) + offset;
				if ( from <= 0 ) clipped[count++] = previous;
				if ( from * to < 0 ) clipped[count++] = previous + (-from / (to - from)) * (point - previous);
				previous = point;
				from = to;
			}
			for ( int j = 1; j + 1 < count; j++ ) output.Add( new( clipped[0], clipped[j], clipped[j + 1] ) );
		}
	}
}
