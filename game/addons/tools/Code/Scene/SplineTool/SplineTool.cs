namespace Editor;

/// <summary>
/// Places and edits <see cref="SplineComponent"/> points in the viewport. Click a surface to start a spline, then
/// click more surfaces to add points at its end (or its start, with the first point selected). Click the curve to
/// insert a point there without changing its shape. Click a point to select it: drag its arrows to move it and its
/// two handles to bend the curve through it. Delete removes the selected point, Escape deselects.
/// </summary>
[EditorTool( "tools.spline-tool" )]
[Title( "Splines" )]
[Icon( "timeline" )]
[Alias( "splinetool" )]
[Group( "Scene" )]
public sealed class SplineTool : EditorTool
{
	/// <summary>
	/// The selected point's numbers, and the spline's.
	/// </summary>
	public sealed class Numbers
	{
		[Property, Step( 1 )] public float X { get; set; }
		[Property, Step( 1 )] public float Y { get; set; }
		[Property, Step( 1 )] public float Z { get; set; }
		[Property, Range( -180, 180 ), Step( 1 )] public float Roll { get; set; }
		[Property, Step( 0.05f )] public float Scale { get; set; } = 1;
		[Property] public Spline.HandleMode Mode { get; set; }
		[Property] public bool Closed { get; set; }
	}

	static readonly Numbers Current = new();

	SplineComponent _spline;
	int _point = -1;
	IDisposable _undo;
	bool _syncing;
	Label _info;

	public SplineTool()
	{
		AllowGameObjectSelection = false;
	}

	public override Widget CreateToolSidebar()
	{
		var sidebar = new Sidebar( this );
		sidebar.MinimumWidth = 300;
		var so = Current.GetSerialized();
		so.OnPropertyChanged += OnNumberChanged;

		_info = new Label( "" );
		sidebar.Layout.Add( _info );

		var point = sidebar.AddGroup( "Point" );
		foreach ( var name in new[] { nameof( Numbers.X ), nameof( Numbers.Y ), nameof( Numbers.Z ), nameof( Numbers.Roll ), nameof( Numbers.Scale ) } )
		{
			var row = Layout.Row();
			row.Spacing = 4;
			var label = new Label( name );
			label.FixedWidth = 48;
			row.Add( label );
			row.Add( ControlWidget.Create( so.GetProperty( name ) ), 1 );
			point.Add( row );
		}
		point.Add( ControlSheet.CreateRow( so.GetProperty( nameof( Numbers.Mode ) ) ) );

		var spline = sidebar.AddGroup( "Spline" );
		spline.Add( ControlSheet.CreateRow( so.GetProperty( nameof( Numbers.Closed ) ) ) );

		var buttons = Layout.Row();
		buttons.Spacing = 4;
		buttons.Add( new Button( "Delete Point" ) { Clicked = DeletePoint } );
		buttons.Add( new Button( "New Spline" ) { Clicked = Deselect } );
		sidebar.Layout.Add( buttons );

		var help = new Label( "Click a surface to start a spline or add a point at its end.  Click the curve to insert a point.  Drag a point's arrows to move it, its handles to bend the curve.  Del deletes the point, Esc deselects." );
		help.WordWrap = true;
		help.Color = Theme.TextControl.WithAlpha( 0.6f );
		sidebar.Layout.Add( help );
		sidebar.Layout.AddStretchCell();
		UpdateInfo();
		return sidebar;
	}

	sealed class Sidebar( SplineTool tool ) : ToolSidebarWidget
	{
		[Shortcut( "editor.delete", "DEL", typeof( SceneViewWidget ) )]
		public void Delete() => tool.DeletePoint();

		[Shortcut( "tools.spline-tool.deselect", "ESC", typeof( SceneViewWidget ) )]
		public void Escape()
		{
			if ( tool._point >= 0 ) tool.SelectPoint( -1 );
			else tool.Deselect();
		}
	}

	void UpdateInfo()
	{
		if ( _info is null || !_info.IsValid ) return;
		if ( !_spline.IsValid() ) { _info.Text = "No spline"; return; }
		var point = _point >= 0 ? $"Point {_point + 1} of {_spline.PointCount}" : $"{_spline.PointCount} points";
		_info.Text = $"{point}   Length {_spline.Length:0.#}";
	}

	void OnNumberChanged( SerializedProperty property )
	{
		if ( _syncing || !_spline.IsValid() ) return;
		using ( Undo( "Edit Spline" ) )
		{
			if ( property.Name == nameof( Numbers.Closed ) )
			{
				_spline.IsLoop = Current.Closed;
			}
			else if ( _point >= 0 && _point < _spline.PointCount )
			{
				if ( property.Name is nameof( Numbers.X ) or nameof( Numbers.Y ) or nameof( Numbers.Z ) )
					SplineEditing.Move( _spline, _point, new Vector3( Current.X, Current.Y, Current.Z ) );
				else if ( property.Name == nameof( Numbers.Mode ) )
					SplineEditing.SetMode( _spline, _point, Current.Mode );
				else if ( property.Name is nameof( Numbers.Roll ) or nameof( Numbers.Scale ) )
					SplineEditing.SetRollAndScale( _spline, _point, Current.Roll, new Vector3( MathF.Max( Current.Scale, 0.01f ) ) );
			}
		}
		SyncNumbers();
	}

	void SyncNumbers()
	{
		_syncing = true;
		if ( _spline.IsValid() )
		{
			Current.Closed = _spline.IsLoop;
			if ( _point >= 0 && _point < _spline.PointCount )
			{
				var point = _spline.Spline.GetPoint( _point );
				var world = _spline.WorldTransform.PointToWorld( point.Position );
				Current.X = MathF.Round( world.x, 2 );
				Current.Y = MathF.Round( world.y, 2 );
				Current.Z = MathF.Round( world.z, 2 );
				Current.Roll = MathF.Round( point.Roll, 2 );
				Current.Scale = MathF.Round( point.Scale.y, 3 );
				Current.Mode = point.Mode;
			}
		}
		_syncing = false;
		UpdateInfo();
	}

	IDisposable Undo( string title ) => SceneEditorSession.Active.UndoScope( title ).WithComponentChanges( _spline ).Push();

	void Target( SplineComponent spline, int point )
	{
		_spline = spline;
		_point = spline.IsValid() ? Math.Min( point, spline.PointCount - 1 ) : -1;
		if ( spline.IsValid() ) Selection.Set( spline.GameObject );
		else Selection.Clear();
		SyncNumbers();
	}

	void SelectPoint( int point )
	{
		_point = point;
		SyncNumbers();
	}

	void Deselect()
	{
		EndDrag();
		Target( null, -1 );
	}

	void DeletePoint()
	{
		if ( !_spline.IsValid() || _point < 0 || _point >= _spline.PointCount ) return;
		using ( Undo( "Delete Spline Point" ) ) SplineEditing.Delete( _spline, _point );
		SelectPoint( Math.Min( _point, _spline.PointCount - 1 ) );
	}

	public override void OnSelectionChanged()
	{
		base.OnSelectionChanged();
		var spline = Selection.OfType<GameObject>().Select( x => x.Components.Get<SplineComponent>() ).FirstOrDefault( x => x is not null );
		if ( spline != _spline ) { _spline = spline; _point = -1; SyncNumbers(); }
	}

	public override void OnDisabled()
	{
		base.OnDisabled();
		EndDrag();
	}

	void BeginDrag( string title )
	{
		_undo ??= Undo( title );
	}

	void EndDrag()
	{
		_undo?.Dispose();
		_undo = null;
	}

	static float PointSize( Vector3 world ) => Gizmo.Camera.Position.Distance( world ) / 300.0f;

	SceneTraceResult TraceSurface( Ray ray )
	{
		var trace = Scene.Trace.Ray( ray, Gizmo.RayDepth ).UseRenderMeshes( true ).UsePhysicsWorld( false ).WithoutTags( "hidden" );
		if ( _spline.IsValid() ) trace = trace.IgnoreGameObjectHierarchy( _spline.GameObject );
		return trace.Run();
	}

	public override void OnUpdate()
	{
		if ( _spline is not null && !_spline.IsValid() ) Target( null, -1 );
		if ( _point >= (_spline?.PointCount ?? 0) ) SelectPoint( -1 );
		if ( _undo is not null && !Gizmo.IsLeftMouseDown ) { EndDrag(); SyncNumbers(); }

		using var scope = Gizmo.Scope( "spline-tool" );
		Gizmo.Draw.IgnoreDepth = true;

		if ( _spline.IsValid() ) DrawPoints();

		if ( Gizmo.Pressed.Any || Gizmo.HasHovered ) return;

		// The curve under the cursor: where a click inserts a point.
		float insertAt = 0;
		bool onCurve = _spline.IsValid() && _spline.PointCount >= 2 && SplineEditing.PickCurve( _spline, Gizmo.CurrentRay, PointSize, out insertAt );
		if ( onCurve )
		{
			var at = _spline.GetWorldPositionAtDistance( insertAt );
			Gizmo.Draw.Color = Color.White;
			Gizmo.Draw.LineSphere( new Sphere( at, PointSize( at ) * 1.5f ) );
		}

		var hit = onCurve ? default : TraceSurface( Gizmo.CurrentRay );
		if ( !onCurve && hit.Hit )
		{
			Gizmo.Draw.Color = Color.White.WithAlpha( 0.6f );
			Gizmo.Draw.SolidSphere( hit.HitPosition, PointSize( hit.HitPosition ) );
			if ( _spline.IsValid() && _spline.PointCount > 0 )
			{
				int from = _point == 0 && _spline.PointCount > 1 ? 0 : _spline.PointCount - 1;
				Gizmo.Draw.Line( _spline.WorldTransform.PointToWorld( _spline.Spline.GetPoint( from ).Position ), hit.HitPosition );
			}
		}

		if ( !Gizmo.WasLeftMousePressed ) return;

		if ( onCurve )
		{
			int index;
			using ( Undo( "Insert Spline Point" ) ) index = SplineEditing.Insert( _spline, insertAt );
			SelectPoint( index );
			return;
		}

		// Another spline's curve: select it.
		foreach ( var other in Scene.GetAllComponents<SplineComponent>() )
		{
			if ( other == _spline || !other.Active || other.PointCount < 2 ) continue;
			if ( SplineEditing.PickCurve( other, Gizmo.CurrentRay, PointSize, out _ ) ) { Target( other, -1 ); return; }
		}

		if ( !hit.Hit ) return;
		if ( !_spline.IsValid() )
		{
			SplineComponent created;
			using ( SceneEditorSession.Active.UndoScope( "Create Spline" ).WithGameObjectCreations().Push() )
				created = SplineEditing.Create( Scene, hit.HitPosition );
			Target( created, 0 );
			return;
		}

		bool atStart = _point == 0 && _spline.PointCount > 1;
		int added;
		using ( Undo( "Add Spline Point" ) ) added = SplineEditing.Append( _spline, hit.HitPosition, atStart );
		SelectPoint( added );
	}

	void DrawPoints()
	{
		var transform = _spline.WorldTransform;
		for ( int i = 0; i < _spline.PointCount; i++ )
		{
			var world = transform.PointToWorld( _spline.Spline.GetPoint( i ).Position );
			var size = PointSize( world );
			using ( Gizmo.Scope( $"spline-point-{i}" ) )
			{
				Gizmo.Hitbox.DepthBias = 0.01f;
				Gizmo.Hitbox.Sphere( new Sphere( world, size * 2 ) );
				if ( Gizmo.WasClicked ) SelectPoint( i );
				bool selected = i == _point;
				Gizmo.Draw.Color = selected ? Color.White : Gizmo.IsHovered ? Color.White.WithAlpha( 0.9f ) : Color.Gray;
				Gizmo.Draw.SolidSphere( world, selected || Gizmo.IsHovered ? size * 1.5f : size );
			}
		}

		if ( _point < 0 || _point >= _spline.PointCount ) return;
		var point = _spline.Spline.GetPoint( _point );
		var position = transform.PointToWorld( point.Position );

		using ( Gizmo.Scope( "spline-move" ) )
		{
			if ( Gizmo.Control.Position( "point", position, out var moved ) )
			{
				BeginDrag( "Move Spline Point" );
				SplineEditing.Move( _spline, _point, moved );
				SyncNumbers();
			}
		}

		if ( point.Mode == Spline.HandleMode.Linear ) return;
		DrawHandle( position, transform.PointToWorld( point.Position + point.In ), false );
		DrawHandle( position, transform.PointToWorld( point.Position + point.Out ), true );
	}

	void DrawHandle( Vector3 point, Vector3 handle, bool outHandle )
	{
		Gizmo.Draw.Color = Color.Gray;
		Gizmo.Draw.Line( point, handle );
		var size = PointSize( handle ) * 0.8f;
		using ( Gizmo.Scope( outHandle ? "spline-out" : "spline-in" ) )
		{
			Gizmo.Hitbox.DepthBias = 0.01f;
			Gizmo.Hitbox.Sphere( new Sphere( handle, size * 2 ) );
			if ( Gizmo.Pressed.This )
			{
				// Drag in the plane through the handle facing the camera.
				var plane = new Plane( handle, Gizmo.Camera.Rotation.Forward );
				if ( plane.TryTrace( Gizmo.CurrentRay, out var at, true ) )
				{
					BeginDrag( "Bend Spline" );
					SplineEditing.MoveHandle( _spline, _point, outHandle, at );
					SyncNumbers();
				}
			}
			Gizmo.Draw.Color = Gizmo.IsHovered || Gizmo.Pressed.This ? Color.White : Color.Gray;
			Gizmo.Draw.SolidBox( BBox.FromPositionAndSize( handle, size * 1.5f ) );
		}
	}
}
