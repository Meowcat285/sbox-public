namespace Sandbox.Clutter;

/// <summary>
/// The surface a brush stamps clutter onto, for <see cref="Scatterer"/>'s ground traces: a plane through
/// <see cref="Center"/> facing <see cref="Up"/>. Each scattered point's offset from the centre in x and y is laid across
/// that plane, and its trace looks back along <see cref="Up"/> for the first surface facing the brush that isn't behind
/// another one over the plane: a floor under a ceiling, a wall, or a ceiling seen from below.
/// </summary>
internal readonly struct ScatterProjection
{
	/// <summary>
	/// Traces start this far off the brush's plane when they look for a surface over it.
	/// </summary>
	const float Lift = 1f;

	/// <summary>
	/// A trace that reaches a surface over the plane starts this far short of it.
	/// </summary>
	const float Gap = 0.5f;

	public Vector3 Center { get; }

	/// <summary>
	/// Unit direction out of the surface towards the brush. Unaligned instances stand along it.
	/// </summary>
	public Vector3 Up { get; }

	/// <summary>
	/// How far each side of the plane the traces reach.
	/// </summary>
	public float Span { get; }

	/// <summary>
	/// World direction of a point's x offset across the plane.
	/// </summary>
	public Vector3 AxisX { get; }

	/// <summary>
	/// World direction of a point's y offset across the plane.
	/// </summary>
	public Vector3 AxisY { get; }

	/// <summary>
	/// How far over the brush's centre the space is open (to just under a ceiling over it), at most <see cref="Span"/>;
	/// see <see cref="WithHeadroom"/>.
	/// </summary>
	public float Headroom { get; init; }

	public ScatterProjection( Vector3 center, Vector3 up, float span )
	{
		up = up.IsNearZeroLength ? Vector3.Up : up.Normal;

		Center = center;
		Up = up;
		Span = MathF.Max( span, Lift * 2f );
		Headroom = Span;

		// A level plane keeps the world's x and y, so a floor brush lays points out exactly as before
		if ( MathF.Abs( up.z ) > 0.999f )
		{
			AxisX = Vector3.Forward;
			AxisY = Vector3.Cross( up, AxisX ).Normal;
		}
		else
		{
			AxisX = Vector3.Cross( Vector3.Up, up ).Normal;
			AxisY = Vector3.Cross( up, AxisX ).Normal;
		}
	}

	/// <summary>
	/// The plane's frame: forward along <see cref="AxisX"/>, up along <see cref="Up"/>. Identity for a floor.
	/// </summary>
	public Rotation Frame => Rotation.LookAt( AxisX, Up );

	/// <summary>
	/// Whether the plane is a level floor, where scattered instances need no turning.
	/// </summary>
	public bool IsFloor => Up.z > 0.999f;

	/// <summary>
	/// The cube the traces stay in, passed to the scatterer as the scene's bounds.
	/// </summary>
	public BBox Bounds => BBox.FromPositionAndSize( Center, Span * 2f );

	/// <summary>
	/// Where a point the scatterer laid out in x and y around <see cref="Center"/> sits on the plane.
	/// </summary>
	public Vector3 OnPlane( Vector3 point ) => Center + AxisX * (point.x - Center.x) + AxisY * (point.y - Center.y);

	/// <summary>
	/// This projection with <see cref="Headroom"/> measured: one trace out from the brush's centre.
	/// </summary>
	public ScatterProjection WithHeadroom( in PhysicsTraceBuilder trace )
	{
		var over = trace.Ray( Center + Up * Lift, Center + Up * Span ).Run();
		if ( !over.Hit || over.StartedSolid )
			return this with { Headroom = Span };

		return this with { Headroom = MathF.Max( Lift + over.Fraction * (Span - Lift) - Gap, Lift ) };
	}

	/// <summary>
	/// The surface under <paramref name="point"/> (laid out as <see cref="OnPlane"/> does), or no hit. First it looks out
	/// from the plane for something over it (a ceiling over a floor brush, a table, the far wall) and starts under that, so
	/// the trace can't land on a roof or the far side of a floor; then it takes the first surface down to
	/// <see cref="Span"/> past the plane, if that faces the brush. A surface over the plane that faces the brush (ground
	/// rising above the brush's centre, seen from under it) is the one under the point. No trace starts higher than the
	/// <see cref="Headroom"/> over the centre, and when the space under what's over the point is empty (the point is under
	/// a slab of ground rising across the brush, not under a ceiling) it tries again from that headroom.
	/// </summary>
	public PhysicsTraceResult Trace( in PhysicsTraceBuilder trace, Vector3 point )
	{
		var origin = OnPlane( point );
		var start = Headroom;

		var over = trace.Ray( origin + Up * Lift, origin + Up * Span ).Run();
		if ( over.Hit && !over.StartedSolid )
		{
			if ( Vector3.Dot( over.Normal, Up ) > 0f )
				return over;

			start = MathF.Min( MathF.Max( Lift + over.Fraction * (Span - Lift) - Gap, 0f ), Headroom );
		}

		var down = Down( trace, origin, start );
		if ( !down.Hit && start < Headroom )
			down = Down( trace, origin, Headroom );

		return down;
	}

	PhysicsTraceResult Down( in PhysicsTraceBuilder trace, Vector3 origin, float start )
	{
		var down = trace.Ray( origin + Up * start, origin - Up * Span ).Run();
		if ( down.Hit && (down.StartedSolid || Vector3.Dot( down.Normal, Up ) <= 0f) )
			down.Hit = false;

		return down;
	}
}
