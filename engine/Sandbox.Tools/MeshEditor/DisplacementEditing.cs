using HalfEdgeMesh;
using System;

namespace Editor.MeshEditor;

/// <summary>
/// What a sculpt dab does to the vertices under the brush.
/// </summary>
public enum SculptMode
{
	/// <summary>Push vertices out along the brush normal (Ctrl pulls them in).</summary>
	[Icon( "arrow_upward" )] Raise,
	/// <summary>Pull vertices in along the brush normal (Ctrl pushes them out).</summary>
	[Icon( "arrow_downward" )] Lower,
	/// <summary>Move each vertex toward the average of its neighbours.</summary>
	[Icon( "blur_on" )] Smooth,
	/// <summary>Move vertices onto the plane under the cursor where the stroke started.</summary>
	[Icon( "horizontal_rule" )] Flatten,
	/// <summary>Draw vertices toward the brush center (Ctrl pushes them away).</summary>
	[Icon( "compress" )] Pinch,
	/// <summary>Drag vertices with the cursor.</summary>
	[Icon( "open_with" )] Move,
	/// <summary>Push each vertex out along its own normal, so the surface swells (Ctrl deflates).</summary>
	[Icon( "bubble_chart" )] Inflate,
	/// <summary>Build the surface up to a plane just above the brush's average, filling hollows first (Ctrl cuts down).</summary>
	[Icon( "layers" )] Clay,
	/// <summary>Displace vertices along the brush normal by coherent noise (Ctrl inverts it).</summary>
	[Icon( "grain" )] Noise,
	/// <summary>Wear slopes steeper than <see cref="DisplacementEditing.ErodeSlope"/> down toward their lowest neighbour.</summary>
	[Icon( "landslide" )] Erode,
	/// <summary>Move vertices back to where they were before the first stroke on the mesh.</summary>
	[Icon( "auto_fix_off" )] Erase,
}

/// <summary>
/// How the brush's weight falls from its center (1) to its edge (0), past <see cref="SculptBrush.Hardness"/>.
/// </summary>
public enum SculptFalloff
{
	/// <summary>Straight line from full weight to none.</summary>
	[Icon( "show_chart" )] Linear,
	/// <summary>S-curve: eases out of the center and into the edge.</summary>
	[Icon( "blur_circular" )] Smooth,
	/// <summary>Quarter circle: stays near full weight, drops at the edge, like a dome.</summary>
	[Icon( "circle" )] Spherical,
	/// <summary>Squared: drops fast from the center, a narrow peak.</summary>
	[Icon( "change_history" )] Sharp,
	/// <summary>Full weight across the whole brush.</summary>
	[Icon( "crop_square" )] Constant,
}

/// <summary>
/// Which side of the flatten plane a <see cref="SculptMode.Flatten"/> dab moves.
/// </summary>
public enum SculptFlattenMode
{
	/// <summary>Push vertices toward the flatten plane from both sides.</summary>
	[Icon( "horizontal_rule" )] Center,
	/// <summary>Only raise vertices up to the flatten plane.</summary>
	[Icon( "arrow_upward" )] RaiseOnly,
	/// <summary>Only lower vertices down to the flatten plane.</summary>
	[Icon( "arrow_downward" )] LowerOnly,
}

/// <summary>
/// The brush a dab is made with. Radius is in world units, the rest 0 to 1 unless noted.
/// </summary>
public struct SculptBrush
{
	public SculptMode Mode;
	public SculptFalloff Falloff;
	public SculptFlattenMode FlattenMode;
	public float Radius;
	public float Strength;
	public float Hardness;
	/// <summary>Reverse the mode where it has a reverse (Raise, Lower, Pinch, Inflate, Clay, Noise): Ctrl in the tool.</summary>
	public bool Invert;
	/// <summary>Also move vertices facing away from the hit surface.</summary>
	public bool PaintBackfacing;
	/// <summary>World units per noise feature for <see cref="SculptMode.Noise"/>.</summary>
	public float NoiseScale;
}

/// <summary>
/// The Displacement tool's sculpting on a <see cref="PolygonMesh"/>: a stroke starts with <see cref="SculptStroke.Begin"/>
/// and each dab (<see cref="SculptStroke.Dab"/>) moves the vertices inside the brush by its mode, weighted by the
/// falloff curve. Distances are measured in world space through the mesh's transform; displacements are in the mesh's
/// local space. Dabs read every vertex's position before writing any, so the result doesn't depend on vertex order.
/// </summary>
public static class DisplacementEditing
{
	/// <summary>Local units a full-strength Raise, Lower, Pinch, Inflate, Clay or Noise dab moves a vertex at full weight.</summary>
	public const float Amplitude = 16f;

	/// <summary>Steepest slope (rise over run) <see cref="SculptMode.Erode"/> leaves alone: about 30 degrees.</summary>
	public const float ErodeSlope = 0.577f;

	/// <summary>Noise scale when a brush doesn't set one.</summary>
	public const float DefaultNoiseScale = 32f;

	/// <summary>
	/// The brush weight at <paramref name="t"/>, the distance from the center over the radius: 1 up to
	/// <paramref name="hardness"/>, then down to 0 at the edge along <paramref name="curve"/>; 0 outside.
	/// </summary>
	public static float Weight( SculptFalloff curve, float hardness, float t )
	{
		if ( t > 1f ) return 0f;
		var x = hardness >= 1f ? 0f : ((t - hardness) / (1f - hardness)).Clamp( 0f, 1f );
		return curve switch
		{
			SculptFalloff.Smooth => 1f - x * x * (3f - 2f * x),
			SculptFalloff.Spherical => MathF.Sqrt( MathF.Max( 0f, 1f - x * x ) ),
			SculptFalloff.Sharp => (1f - x) * (1f - x),
			SculptFalloff.Constant => 1f,
			_ => 1f - x,
		};
	}

	/// <summary>
	/// A square image of the falloff, <paramref name="size"/> texels a side, row-major: the brush's weight at each
	/// texel center, as the terrain editor's brush textures hold it.
	/// </summary>
	public static float[] WeightImage( SculptFalloff curve, float hardness, int size )
	{
		size = Math.Max( size, 1 );
		var image = new float[size * size];
		var half = size * 0.5f;
		for ( int y = 0; y < size; y++ )
		{
			for ( int x = 0; x < size; x++ )
			{
				var d = new Vector2( x + 0.5f - half, y + 0.5f - half ).Length / half;
				image[x + y * size] = Weight( curve, hardness, d );
			}
		}
		return image;
	}

	/// <summary>A vertex's normal: the normalized sum of its faces' normals, or up when it has none.</summary>
	public static Vector3 VertexNormal( PolygonMesh mesh, VertexHandle vertex )
	{
		mesh.GetFacesConnectedToVertex( vertex, out var faces );
		var sum = Vector3.Zero;
		if ( faces != null )
		{
			foreach ( var face in faces )
			{
				mesh.ComputeFaceNormal( face, out var n );
				sum += n;
			}
		}
		return sum.LengthSquared > 1e-8f ? sum.Normal : Vector3.Up;
	}

	/// <summary>The normalized sum of the vertex normals within <paramref name="worldRadius"/> of a world point, or up.</summary>
	public static Vector3 AverageNormal( PolygonMesh mesh, Vector3 worldCenter, float worldRadius )
	{
		var sum = Vector3.Zero;
		var radiusSq = worldRadius * worldRadius;
		foreach ( var vertex in mesh.VertexHandles )
		{
			var worldPos = mesh.Transform.PointToWorld( mesh.GetVertexPosition( vertex ) );
			if ( (worldPos - worldCenter).LengthSquared > radiusSq ) continue;
			sum += VertexNormal( mesh, vertex );
		}
		return sum.LengthSquared > 0.001f ? sum.Normal : Vector3.Up;
	}

	/// <summary>Vertices on an open edge (an edge with one face), by index.</summary>
	public static HashSet<int> BoundaryVertices( PolygonMesh mesh )
	{
		var edgeFaceCount = new Dictionary<long, int>();
		foreach ( var face in mesh.FaceHandles )
		{
			mesh.GetVerticesConnectedToFace( face, out var verts );
			if ( verts == null ) continue;
			for ( var i = 0; i < verts.Length; i++ )
			{
				var key = EdgeKey( verts[i], verts[(i + 1) % verts.Length] );
				edgeFaceCount[key] = edgeFaceCount.GetValueOrDefault( key ) + 1;
			}
		}

		var boundary = new HashSet<int>();
		foreach ( var face in mesh.FaceHandles )
		{
			mesh.GetVerticesConnectedToFace( face, out var verts );
			if ( verts == null ) continue;
			for ( var i = 0; i < verts.Length; i++ )
			{
				var a = verts[i];
				var b = verts[(i + 1) % verts.Length];
				if ( edgeFaceCount[EdgeKey( a, b )] != 1 ) continue;
				boundary.Add( a.Index );
				boundary.Add( b.Index );
			}
		}
		return boundary;
	}

	static long EdgeKey( VertexHandle a, VertexHandle b ) => ((long)Math.Min( a.Index, b.Index ) << 32) | (uint)Math.Max( a.Index, b.Index );
}

/// <summary>
/// One sculpt stroke on one mesh: the plane and normal it started on, and the scratch lists its dabs reuse.
/// </summary>
public sealed class SculptStroke
{
	public PolygonMesh Mesh { get; private set; }

	/// <summary>Where the stroke started, in the mesh's local space.</summary>
	public Vector3 PlanePoint { get; private set; }

	/// <summary>The surface normal where the stroke started, in the mesh's local space.</summary>
	public Vector3 PlaneNormal { get; private set; }

	/// <summary>
	/// Where each vertex sits before any sculpting, by index, for <see cref="SculptMode.Erase"/>. Vertices missing from it
	/// aren't erased.
	/// </summary>
	public IReadOnlyDictionary<int, Vector3> BasePositions { get; private set; }

	// Keeps the noise lattice, where Perlin noise is zero, off round coordinates.
	static readonly Vector3 NoiseOffset = new( 0.31f, 0.57f, 0.73f );

	HashSet<int> _boundary;
	readonly List<VertexHandle> _vertices = new();
	readonly List<float> _weights = new();
	readonly List<Vector3> _targets = new();

	/// <summary>
	/// Start a stroke on <paramref name="mesh"/> at a world point on a face with local normal <paramref name="localNormal"/>.
	/// </summary>
	public void Begin( PolygonMesh mesh, Vector3 worldHit, Vector3 localNormal, IReadOnlyDictionary<int, Vector3> basePositions = null )
	{
		Mesh = mesh;
		PlanePoint = mesh.Transform.PointToLocal( worldHit );
		PlaneNormal = localNormal.LengthSquared > 1e-8f ? localNormal.Normal : Vector3.Up;
		BasePositions = basePositions;
		_boundary = null;
	}

	/// <summary>
	/// Make one dab at a world point. <paramref name="localNormal"/> is the direction Raise, Lower, Clay, Noise and Erode
	/// work along (the tool's Normal setting), <paramref name="hitNormal"/> the hit face's normal for the backface test,
	/// <paramref name="localMove"/> the cursor's motion for <see cref="SculptMode.Move"/>, and
	/// <paramref name="allowed"/> the vertex indices that may move (null for all). Returns how many vertices moved.
	/// </summary>
	public int Dab( in SculptBrush brush, Vector3 worldCenter, Vector3 localNormal, Vector3 hitNormal = default,
		Vector3 localMove = default, IReadOnlySet<int> allowed = null )
	{
		var mesh = Mesh;
		if ( mesh is null || brush.Radius <= 0f ) return 0;

		var n = localNormal.LengthSquared > 1e-8f ? localNormal.Normal : PlaneNormal;
		var facing = hitNormal.LengthSquared > 1e-8f ? hitNormal : n;
		var radiusSq = brush.Radius * brush.Radius;
		var localCenter = mesh.Transform.PointToLocal( worldCenter );
		var sign = brush.Invert ? -1f : 1f;

		// Gather what's under the brush and its weight.
		_vertices.Clear();
		_weights.Clear();
		_targets.Clear();
		var weightSum = 0f;
		var weightedPos = Vector3.Zero;
		foreach ( var vertex in mesh.VertexHandles )
		{
			if ( allowed != null && !allowed.Contains( vertex.Index ) ) continue;
			var local = mesh.GetVertexPosition( vertex );
			var distSq = (mesh.Transform.PointToWorld( local ) - worldCenter).LengthSquared;
			if ( distSq > radiusSq ) continue;
			if ( !brush.PaintBackfacing && facing.Dot( DisplacementEditing.VertexNormal( mesh, vertex ) ) < 0f ) continue;

			var w = DisplacementEditing.Weight( brush.Falloff, brush.Hardness, MathF.Sqrt( distSq ) / brush.Radius );
			if ( w <= 0f ) continue;
			_vertices.Add( vertex );
			_weights.Add( w );
			weightSum += w;
			weightedPos += local * w;
		}
		if ( _vertices.Count == 0 ) return 0;

		if ( brush.Mode == SculptMode.Smooth )
			_boundary ??= DisplacementEditing.BoundaryVertices( mesh );

		// Clay builds up to a plane a dab's height above (or below) the weighted center of what's under the brush.
		var clayPoint = weightedPos / weightSum + n * (sign * DisplacementEditing.Amplitude * brush.Strength);
		var noiseScale = brush.NoiseScale > 0f ? brush.NoiseScale : DisplacementEditing.DefaultNoiseScale;
		var step = DisplacementEditing.Amplitude * brush.Strength;

		for ( int i = 0; i < _vertices.Count; i++ )
		{
			var vertex = _vertices[i];
			var w = _weights[i];
			var s = brush.Strength * w;
			var p = mesh.GetVertexPosition( vertex );
			var target = p;

			switch ( brush.Mode )
			{
				case SculptMode.Raise:
				case SculptMode.Lower:
					target = p + n * ((brush.Mode == SculptMode.Raise ? sign : -sign) * step * w);
					break;

				case SculptMode.Smooth:
					target = Vector3.Lerp( p, NeighbourAverage( mesh, vertex, p ), s );
					break;

				case SculptMode.Flatten:
					{
						var d = Vector3.Dot( p - PlanePoint, PlaneNormal );
						if ( brush.FlattenMode == SculptFlattenMode.RaiseOnly && d >= 0f ) break;
						if ( brush.FlattenMode == SculptFlattenMode.LowerOnly && d <= 0f ) break;
						target = Vector3.Lerp( p, p - PlaneNormal * d, s );
						break;
					}

				case SculptMode.Pinch:
					{
						var toCenter = localCenter - p;
						var dist = toCenter.Length;
						if ( dist < 0.001f ) break;
						var movement = toCenter / dist * (sign * step * w);
						if ( sign > 0f && movement.Length > dist ) movement = toCenter;
						target = p + movement;
						break;
					}

				case SculptMode.Move:
					target = p + localMove * w;
					break;

				case SculptMode.Inflate:
					target = p + DisplacementEditing.VertexNormal( mesh, vertex ) * (sign * step * w);
					break;

				case SculptMode.Clay:
					{
						var d = Vector3.Dot( p - clayPoint, n );
						if ( sign * d >= 0f ) break;
						target = p - n * (d * s);
						break;
					}

				case SculptMode.Noise:
					{
						var q = p / noiseScale + NoiseOffset;
						var noise = global::Sandbox.Utility.Noise.Perlin( q.x * 33.3f, q.y * 33.3f, q.z * 33.3f ) * 2f - 1f;
						target = p + n * (sign * step * w * noise);
						break;
					}

				case SculptMode.Erode:
					target = Erode( mesh, vertex, p, n, s );
					break;

				case SculptMode.Erase:
					if ( BasePositions != null && BasePositions.TryGetValue( vertex.Index, out var basePos ) )
						target = Vector3.Lerp( p, basePos, s );
					break;
			}

			_targets.Add( target );
		}

		var moved = 0;
		for ( int i = 0; i < _vertices.Count; i++ )
		{
			if ( _targets[i].AlmostEqual( mesh.GetVertexPosition( _vertices[i] ), 1e-5f ) ) continue;
			mesh.SetVertexPosition( _vertices[i], _targets[i] );
			moved++;
		}
		return moved;
	}

	Vector3 NeighbourAverage( PolygonMesh mesh, VertexHandle vertex, Vector3 p )
	{
		mesh.GetEdgesConnectedToVertex( vertex, out var edges );
		if ( edges == null ) return p;

		var onBoundary = _boundary?.Contains( vertex.Index ) ?? false;
		var sum = Vector3.Zero;
		var count = 0;
		foreach ( var edge in edges )
		{
			mesh.GetEdgeVertices( edge, out var a, out var b );
			var neighbour = a == vertex ? b : a;
			if ( !neighbour.IsValid ) continue;
			if ( onBoundary && !_boundary.Contains( neighbour.Index ) ) continue;
			sum += mesh.GetVertexPosition( neighbour );
			count++;
		}
		return count > 0 ? sum / count : p;
	}

	/// <summary>
	/// Thermal erosion along <paramref name="n"/>: where the vertex stands above its lowest neighbour by more than
	/// <see cref="DisplacementEditing.ErodeSlope"/> times the distance across, it drops by half the excess (times s).
	/// </summary>
	static Vector3 Erode( PolygonMesh mesh, VertexHandle vertex, Vector3 p, Vector3 n, float s )
	{
		mesh.GetEdgesConnectedToVertex( vertex, out var edges );
		if ( edges == null ) return p;

		var height = Vector3.Dot( p, n );
		var excess = 0f;
		foreach ( var edge in edges )
		{
			mesh.GetEdgeVertices( edge, out var a, out var b );
			var neighbour = a == vertex ? b : a;
			if ( !neighbour.IsValid ) continue;
			var q = mesh.GetVertexPosition( neighbour );
			var rise = height - Vector3.Dot( q, n );
			var across = q - p;
			var run = (across - n * Vector3.Dot( across, n )).Length;
			excess = MathF.Max( excess, rise - run * DisplacementEditing.ErodeSlope );
		}
		return excess > 0f ? p - n * (excess * 0.5f * s) : p;
	}
}
