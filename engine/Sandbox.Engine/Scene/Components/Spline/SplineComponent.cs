namespace Sandbox;

/// <summary>
/// A curve through points in this GameObject's space: each point has a position, in and out tangents, roll and scale,
/// and the curve can be open or closed. Evaluate it by distance along it. Other components follow it:
/// <see cref="CableComponent.Spline"/> builds a cable along it and <see cref="VerletRope.Spline"/> starts a rope in its shape.
/// The scene editor's Spline tool places, moves, inserts and deletes its points.
/// </summary>
[Title( "Spline" ), Category( "World" ), Icon( "timeline" )]
public sealed class SplineComponent : Component, Component.ExecuteInEditor
{
	Spline _spline;
	List<Vector3> _polyline = new();
	int _polylineVersion = -1;

	/// <summary>
	/// The curve, in this GameObject's local space. Edit it through its methods; each edit raises <see cref="Changed"/>.
	/// </summary>
	[Property, Hide]
	public Spline Spline
	{
		get => _spline ??= Watch( new Spline() );
		set
		{
			if ( _spline == value ) return;
			if ( _spline is not null ) _spline.SplineChanged -= OnSplineChanged;
			_spline = Watch( value ?? new Spline() );
			OnSplineChanged();
		}
	}

	Spline Watch( Spline spline )
	{
		spline.SplineChanged += OnSplineChanged;
		return spline;
	}

	/// <summary>
	/// Whether the curve runs from its last point back to its first.
	/// </summary>
	[Property, Title( "Closed" )]
	public bool IsLoop
	{
		get => Spline.IsLoop;
		set
		{
			// A loop needs two points to close over.
			if ( value && Spline.PointCount < 2 ) return;
			Spline.IsLoop = value;
		}
	}

	/// <summary>
	/// Counts edits: followers compare it to tell when to rebuild.
	/// </summary>
	public int Version { get; private set; }

	/// <summary>
	/// Raised after every edit of the curve.
	/// </summary>
	public event Action Changed;

	void OnSplineChanged()
	{
		Version++;
		Changed?.Invoke();
	}

	/// <summary>
	/// Number of points (a closed curve's closing point isn't counted).
	/// </summary>
	public int PointCount => Spline.PointCount;

	/// <summary>
	/// Length along the curve, in local units.
	/// </summary>
	public float Length => Spline.PointCount < 2 ? 0 : Spline.Length;

	/// <summary>
	/// Position, tangent, roll and scale at a distance along the curve, in local space. Distances clamp to the ends.
	/// </summary>
	public Spline.Sample SampleAtDistance( float distance ) => Spline.SampleAtDistance( Math.Clamp( distance, 0, Length ) );

	/// <summary>
	/// World position at a distance along the curve.
	/// </summary>
	public Vector3 GetWorldPositionAtDistance( float distance ) => WorldTransform.PointToWorld( SampleAtDistance( distance ).Position );

	/// <summary>
	/// World transform at a distance along the curve: forward along its tangent, rolled by its roll.
	/// </summary>
	public Transform GetWorldTransformAtDistance( float distance )
	{
		var sample = SampleAtDistance( distance );
		var forward = sample.Tangent.IsNearZeroLength ? Vector3.Forward : sample.Tangent.Normal;
		var up = sample.Up.IsNearZeroLength ? Vector3.Up : sample.Up;
		var rotation = Rotation.LookAt( forward, up ) * Rotation.FromRoll( sample.Roll );
		return WorldTransform.ToWorld( new Transform( sample.Position, rotation, sample.Scale ) );
	}

	/// <summary>
	/// Distance along the curve of the point on it closest to a world position.
	/// </summary>
	public float GetDistanceClosestTo( Vector3 worldPosition )
	{
		if ( Spline.PointCount < 2 ) return 0;
		return Spline.SampleAtClosestPosition( WorldTransform.PointToLocal( worldPosition ) ).Distance;
	}

	/// <summary>
	/// The curve as a polyline in local space, refined until it is within a tenth of a unit of the curve. Rebuilt
	/// only after an edit; don't keep or change the list.
	/// </summary>
	public IReadOnlyList<Vector3> GetPolyline()
	{
		if ( _polylineVersion == Version ) return _polyline;
		_polylineVersion = Version;
		if ( Spline.PointCount < 2 ) _polyline.Clear();
		else Spline.ConvertToPolyline( ref _polyline );
		return _polyline;
	}

	protected override void DrawGizmos()
	{
		var line = GetPolyline();
		bool selected = Gizmo.IsSelected;
		Gizmo.Draw.IgnoreDepth = selected;
		Gizmo.Draw.LineThickness = selected ? 2 : 1;
		Gizmo.Draw.Color = Color.White.WithAlpha( selected ? 0.9f : 0.35f );
		for ( int i = 1; i < line.Count; i++ ) Gizmo.Draw.Line( line[i - 1], line[i] );
		if ( !selected ) return;

		for ( int i = 0; i < Spline.PointCount; i++ )
		{
			var point = Spline.GetPoint( i ).Position;
			var size = 2.0f * Gizmo.Camera.Position.Distance( WorldTransform.PointToWorld( point ) ) / 1000.0f;
			Gizmo.Draw.SolidSphere( point, size );
		}
	}
}
