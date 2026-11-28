namespace Editor;

/// <summary>
/// Places and orients decals and conforming overlays on surfaces. Click a surface to place one, lying on it and facing
/// out along its normal; drag to slide it over surfaces, the normal followed. The box handles set width, height and
/// projection depth, the ring the rotation. Overlays the .vmap importer made from Hammer static overlays edit the same way.
/// </summary>
[EditorTool( "tools.decal-tool" )]
[Title( "Decals" )]
[Icon( "branding_watermark" )]
[Alias( "decaltool" )]
[Group( "Scene" )]
public sealed class DecalTool : EditorTool
{
	public enum PlaceMode
	{
		/// <summary>
		/// A Decal component: projected on whatever is under it when drawn.
		/// </summary>
		Decal,
		/// <summary>
		/// A conforming overlay: a mesh cut from the surfaces under it, as Hammer's static overlays.
		/// </summary>
		Overlay,
	}

	/// <summary>
	/// What the next click places, and the selected decal or overlay's numbers.
	/// </summary>
	public sealed class Settings
	{
		[Property, Step( 1 )] public float Width { get; set; } = 64;
		[Property, Step( 1 )] public float Height { get; set; } = 64;
		[Property, Range( -180, 180 ), Step( 1 )] public float Rotation { get; set; } = 0;
		[Property, Title( "Depth" ), Step( 1 )] public float Depth { get; set; } = 16;
		[Property] public PlaceMode Mode { get; set; } = PlaceMode.Decal;
		[Property, ShowIf( nameof( Mode ), PlaceMode.Decal )] public DecalDefinition Definition { get; set; }
		[Property, ShowIf( nameof( Mode ), PlaceMode.Overlay )] public Material Material { get; set; }
	}

	static readonly Settings Current = new();

	public DecalTool()
	{
		AllowGameObjectSelection = false;
	}

	/// <summary>
	/// The selected decal or overlay, in the tool's terms: where it sits, its normal, roll, size and depth.
	/// </summary>
	sealed class Target
	{
		public GameObject GameObject;
		public Decal Decal;
		public MeshComponent Overlay;
		public Vector3 Position;
		public Vector3 Normal;
		public float Roll;
		public Vector2 Size;
		public float Depth;

		// An overlay's guide, read once per edit so dragging re-projects the same shape.
		OverlayGuideState _guide;

		public Transform Frame => new( Position, SurfaceOverlay.Orient( Normal, Roll ) );

		public static Target From( GameObject go )
		{
			if ( !go.IsValid() ) return null;
			if ( go.Components.Get<Decal>() is { } decal )
			{
				var (size, rotation, depth) = SurfaceOverlay.ReadDecal( decal );
				var scale = go.WorldScale;
				return new Target
				{
					GameObject = go,
					Decal = decal,
					Position = go.WorldPosition,
					Normal = -go.WorldRotation.Forward,
					Roll = SurfaceOverlay.RollOf( go.WorldRotation ) + rotation,
					Size = size * new Vector2( scale.y, scale.z ),
					Depth = depth * scale.x,
				};
			}
			if ( SurfaceOverlay.IsOverlay( go ) )
			{
				var mesh = go.Components.Get<MeshComponent>();
				var frame = SurfaceOverlay.FrameOf( mesh );
				return new Target
				{
					GameObject = go,
					Overlay = mesh,
					Position = frame.Position,
					Normal = frame.Rotation.Backward,
					Roll = SurfaceOverlay.RollOf( frame.Rotation ),
					Size = SurfaceOverlay.SizeOf( mesh ),
					Depth = SurfaceOverlay.DepthOf( mesh, frame ),
				};
			}
			return null;
		}

		public void BeginEdit()
		{
			if ( Overlay.IsValid() ) _guide = new OverlayGuideState( Overlay, Size );
		}

		public void EndEdit() => _guide = null;

		/// <summary>
		/// Write position, normal, roll, size and depth back to the object.
		/// </summary>
		public void Apply()
		{
			Size = new Vector2( MathF.Max( Size.x, 0.5f ), MathF.Max( Size.y, 0.5f ) );
			Depth = MathF.Max( Depth, 0.5f );
			if ( Decal.IsValid() )
			{
				var scale = GameObject.WorldScale;
				GameObject.WorldPosition = Position;
				GameObject.WorldRotation = SurfaceOverlay.Orient( Normal );
				SurfaceOverlay.WriteDecal( Decal, Size / new Vector2( scale.y, scale.z ), Roll, Depth / scale.x );
			}
			else if ( Overlay.IsValid() )
			{
				var guide = _guide ?? new OverlayGuideState( Overlay, SurfaceOverlay.SizeOf( Overlay ) );
				guide.Apply( Overlay, Frame, Size, Depth );
			}
		}
	}

	/// <summary>
	/// An overlay as it was when an edit began: sizes scale from it, so a drag never re-reads its own output.
	/// </summary>
	sealed class OverlayGuideState( MeshComponent overlay, Vector2 size )
	{
		readonly PolygonMesh _mesh = overlay.Mesh;
		readonly Transform _world = overlay.WorldTransform;

		public void Apply( MeshComponent target, Transform frame, Vector2 newSize, float depth )
		{
			var scale = new Vector2( newSize.x / MathF.Max( size.x, 0.001f ), newSize.y / MathF.Max( size.y, 0.001f ) );
			SurfaceOverlay.Edit( target, _mesh, _world, frame, scale, depth );
		}
	}

	Target _target;
	GameObject _targetObject;
	bool _moving;
	IDisposable _undo;
	Vector2 _grab;
	Vector3 _pressPoint;

	public override Widget CreateToolSidebar()
	{
		var sidebar = new ToolSidebarWidget();
		sidebar.MinimumWidth = 320;
		var so = Current.GetSerialized();
		so.OnPropertyChanged += OnSettingChanged;

		var numbers = sidebar.AddGroup( _target is null ? "Next" : _target.Decal.IsValid() ? "Decal" : "Overlay" );
		// Numbers first, with short labels so the fields get the width.
		foreach ( var name in new[] { nameof( Settings.Width ), nameof( Settings.Height ), nameof( Settings.Rotation ), nameof( Settings.Depth ) } )
		{
			var row = Layout.Row();
			row.Spacing = 4;
			var label = new Label( name );
			label.FixedWidth = 56;
			row.Add( label );
			row.Add( ControlWidget.Create( so.GetProperty( name ) ), 1 );
			numbers.Add( row );
		}

		var place = sidebar.AddGroup( "Place" );
		place.Add( ControlSheet.CreateRow( so.GetProperty( nameof( Settings.Mode ) ) ) );
		place.Add( ControlSheet.CreateRow( so.GetProperty( nameof( Settings.Definition ) ) ) );
		place.Add( ControlSheet.CreateRow( so.GetProperty( nameof( Settings.Material ) ) ) );

		var help = new Label( "Click a surface to place.  Drag to slide over surfaces.  Box handles: width, height, depth.  Ring: rotation.  Click a decal or overlay to select it, empty space to deselect." );
		help.WordWrap = true;
		help.Color = Theme.TextControl.WithAlpha( 0.6f );
		sidebar.Layout.Add( help );
		sidebar.Layout.AddStretchCell();
		return sidebar;
	}

	bool _syncing;

	void OnSettingChanged( SerializedProperty property )
	{
		if ( _syncing ) return;
		if ( property.Name == nameof( Settings.Definition ) && Current.Definition is { } definition && _target is null )
		{
			// A new definition places at its own size.
			_syncing = true;
			Current.Width = definition.Width;
			Current.Height = definition.Height;
			_syncing = false;
		}
		if ( _target is null || property.Name is not (nameof( Settings.Width ) or nameof( Settings.Height ) or nameof( Settings.Rotation ) or nameof( Settings.Depth )) ) return;
		using ( Undo( "Edit Decal" ) )
		{
			_target.Size = new Vector2( Current.Width, Current.Height );
			_target.Roll = Current.Rotation;
			_target.Depth = Current.Depth;
			_target.Apply();
		}
	}

	IDisposable Undo( string title )
	{
		var scope = SceneEditorSession.Active.UndoScope( title ).WithGameObjectChanges( _target.GameObject, GameObjectUndoFlags.Properties );
		if ( _target.Decal.IsValid() ) scope = scope.WithComponentChanges( _target.Decal );
		if ( _target.Overlay.IsValid() ) scope = scope.WithComponentChanges( _target.Overlay );
		return scope.Push();
	}

	void SyncSettings()
	{
		if ( _target is null ) return;
		_syncing = true;
		Current.Width = MathF.Round( _target.Size.x, 2 );
		Current.Height = MathF.Round( _target.Size.y, 2 );
		Current.Rotation = MathF.Round( _target.Roll, 2 );
		Current.Depth = MathF.Round( _target.Depth, 2 );
		_syncing = false;
	}

	public override void OnSelectionChanged()
	{
		base.OnSelectionChanged();
		RefreshTarget();
	}

	void RefreshTarget()
	{
		var go = Selection.OfType<GameObject>().FirstOrDefault();
		if ( go == _targetObject && _target is not null ) return;
		_targetObject = go;
		_target = Target.From( go );
		SyncSettings();
	}

	public override void OnDisabled()
	{
		base.OnDisabled();
		EndInteraction();
	}

	void EndInteraction()
	{
		_moving = false;
		_target?.EndEdit();
		_undo?.Dispose();
		_undo = null;
		if ( _target is not null )
		{
			_target = Target.From( _target.GameObject );
			SyncSettings();
		}
	}

	SceneTraceResult TraceSurface( Ray ray )
	{
		var trace = Scene.Trace.Ray( ray, Gizmo.RayDepth ).UseRenderMeshes( true ).UsePhysicsWorld( false ).WithoutTags( "hidden", SurfaceOverlay.Tag );
		if ( _target?.GameObject is { } go && go.IsValid() ) trace = trace.IgnoreGameObjectHierarchy( go );
		return trace.Run();
	}

	public override void OnUpdate()
	{
		if ( _targetObject is not null && !_targetObject.IsValid() ) { _target = null; _targetObject = null; }
		if ( _target is null && Selection.OfType<GameObject>().FirstOrDefault() is { } selected && selected != _targetObject ) RefreshTarget();

		if ( _moving )
		{
			if ( !Gizmo.IsLeftMouseDown )
			{
				EndInteraction();
			}
			else
			{
				var tr = TraceSurface( Gizmo.CurrentRay );
				// A click without a drag leaves it where it is.
				if ( tr.Hit && tr.HitPosition.Distance( _pressPoint ) > 0.01f )
				{
					_pressPoint = new Vector3( float.MaxValue );
					var rotation = SurfaceOverlay.Orient( tr.Normal, _target.Roll );
					_target.Position = tr.HitPosition - rotation * new Vector3( 0, _grab.x, _grab.y );
					_target.Normal = tr.Normal;
					_target.Apply();
					SyncSettings();
				}
			}
			DrawTarget( false );
			return;
		}

		bool handlesBusy = Gizmo.Pressed.Any;
		if ( _target is not null ) DrawTarget( true );
		else if ( !Gizmo.HasHovered ) DrawPreview();

		if ( handlesBusy && !Gizmo.IsLeftMouseDown && _undo is not null ) EndInteraction();
		if ( handlesBusy || Gizmo.HasHovered || !Gizmo.WasLeftMousePressed ) return;

		// A click: select the decal or overlay under the cursor, or place a new one on the surface.
		var picked = Pick( Gizmo.CurrentRay, Gizmo.RayDepth );
		if ( picked is not null )
		{
			Selection.Set( picked.GameObject );
			_targetObject = picked.GameObject;
			_target = picked;
			SyncSettings();
			BeginMove();
			return;
		}

		var hit = TraceSurface( Gizmo.CurrentRay );
		if ( !hit.Hit ) { Selection.Clear(); return; }
		var created = Place( hit.HitPosition, hit.Normal );
		if ( created is null ) return;
		Selection.Set( created );
		_targetObject = created;
		_target = Target.From( created );
		SyncSettings();
	}

	void BeginMove()
	{
		_moving = true;
		// Hold it where it was grabbed: the press point's place in its own plane.
		var press = TraceSurface( Gizmo.CurrentRay );
		_pressPoint = press.Hit ? press.HitPosition : _target.Position;
		var local = _target.Frame.PointToLocal( _pressPoint );
		_grab = new Vector2( local.y, local.z );
		_target.BeginEdit();
		_undo = Undo( "Move Decal" );
	}

	GameObject Place( Vector3 position, Vector3 normal )
	{
		using var scope = SceneEditorSession.Active.UndoScope( Current.Mode == PlaceMode.Decal ? "Place Decal" : "Place Overlay" ).WithGameObjectCreations().Push();
		var frame = new Transform( position, SurfaceOverlay.Orient( normal ) );
		var size = new Vector2( MathF.Max( Current.Width, 0.5f ), MathF.Max( Current.Height, 0.5f ) );
		if ( Current.Mode == PlaceMode.Decal )
		{
			var go = new GameObject( Scene, true, Current.Definition?.ResourceName ?? "Decal" );
			go.WorldTransform = frame;
			var decal = go.Components.Create<Decal>();
			if ( Current.Definition is not null ) decal.Decals = [Current.Definition];
			SurfaceOverlay.WriteDecal( decal, size, Current.Rotation, Current.Depth );
			return go;
		}
		var material = Current.Material ?? Material.Load( "materials/default/white.vmat" );
		return SurfaceOverlay.CreateOverlay( Scene, material, new Transform( position, SurfaceOverlay.Orient( normal, Current.Rotation ) ), size, Current.Depth );
	}

	/// <summary>
	/// The nearest decal or overlay the ray goes through.
	/// </summary>
	Target Pick( Ray ray, float depth )
	{
		GameObject best = null;
		float bestDistance = float.MaxValue;
		foreach ( var decal in Scene.GetAllComponents<Decal>() )
		{
			if ( !decal.Active || decal.GameObject.Flags.HasFlag( GameObjectFlags.NotSaved ) ) continue;
			var target = Target.From( decal.GameObject );
			if ( target is null ) continue;
			var box = new BBox( new Vector3( -target.Depth * 0.5f, -target.Size.x * 0.5f, -target.Size.y * 0.5f ), new Vector3( target.Depth * 0.5f, target.Size.x * 0.5f, target.Size.y * 0.5f ) );
			var local = ray.ToLocal( target.Frame );
			if ( box.Trace( local, depth, out var distance ) && distance < bestDistance ) { bestDistance = distance; best = decal.GameObject; }
		}
		var tr = Scene.Trace.Ray( ray, depth ).UseRenderMeshes( true ).UsePhysicsWorld( false ).WithoutTags( "hidden" ).Run();
		if ( tr.Hit && tr.Distance < bestDistance && tr.GameObject is { } hitObject && SurfaceOverlay.IsOverlay( hitObject ) ) best = hitObject;
		else if ( tr.Hit && tr.Distance < bestDistance )
		{
			// Overlays aren't always hit first (they lie on their surface): look for one under the hit point.
			foreach ( var mesh in Scene.GetAllComponents<MeshComponent>() )
			{
				if ( !mesh.Active || mesh.Mesh is null || !mesh.Mesh.CalculateBounds( mesh.WorldTransform ).Grow( 1 ).Contains( tr.HitPosition ) ) continue;
				if ( SurfaceOverlay.IsOverlay( mesh.GameObject ) && SurfaceOverlay.Covers( mesh, tr.HitPosition ) ) { best = mesh.GameObject; break; }
			}
		}
		return best is null ? null : Target.From( best );
	}

	void DrawPreview()
	{
		var tr = TraceSurface( Gizmo.CurrentRay );
		if ( !tr.Hit ) return;
		var frame = new Transform( tr.HitPosition, SurfaceOverlay.Orient( tr.Normal, Current.Rotation ) );
		using ( Gizmo.Scope( "decal-preview", frame ) )
		{
			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.Color = Color.White.WithAlpha( 0.5f );
			DrawOutline( new Vector2( Current.Width, Current.Height ), Current.Depth );
		}
	}

	static void DrawOutline( Vector2 size, float depth )
	{
		float w = size.x * 0.5f, h = size.y * 0.5f;
		Gizmo.Draw.Line( new Vector3( 0, w, h ), new Vector3( 0, -w, h ) );
		Gizmo.Draw.Line( new Vector3( 0, -w, h ), new Vector3( 0, -w, -h ) );
		Gizmo.Draw.Line( new Vector3( 0, -w, -h ), new Vector3( 0, w, -h ) );
		Gizmo.Draw.Line( new Vector3( 0, w, -h ), new Vector3( 0, w, h ) );
		// Up marker: which way the texture's top faces.
		Gizmo.Draw.Line( new Vector3( 0, 0, h ), new Vector3( 0, 0, h + MathF.Min( w, h ) * 0.25f ) );
		Gizmo.Draw.Line( Vector3.Zero, new Vector3( -MathF.Min( depth * 0.5f, 16 ), 0, 0 ) );
	}

	void DrawTarget( bool handles )
	{
		var target = _target;
		var frame = target.Frame;
		using ( Gizmo.Scope( "decal-target", frame ) )
		{
			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.Color = Color.White.WithAlpha( 0.8f );
			DrawOutline( target.Size, target.Depth );
			if ( !handles ) return;

			var box = new BBox( new Vector3( -target.Depth * 0.5f, -target.Size.x * 0.5f, -target.Size.y * 0.5f ), new Vector3( target.Depth * 0.5f, target.Size.x * 0.5f, target.Size.y * 0.5f ) );
			if ( Gizmo.Control.UpdateBoundingBox( "size", box, out var resized ) )
			{
				BeginHandleEdit( "Resize Decal" );
				var centre = resized.Center;
				target.Position = frame.PointToWorld( new Vector3( 0, centre.y, centre.z ) );
				target.Size = new Vector2( resized.Size.y, resized.Size.z );
				target.Depth = resized.Size.x;
				target.Apply();
				SyncSettings();
			}
			Gizmo.Draw.Color = Color.White.WithAlpha( 0.25f );
			Gizmo.Draw.LineBBox( box );
			Gizmo.Draw.BoundingBox( "size", box );

			using ( Gizmo.GizmoControls.PushFixedScale() )
			{
				if ( Gizmo.Control.RotateSingle( "roll", Color.Gray, out var delta ) )
				{
					BeginHandleEdit( "Rotate Decal" );
					_rawRoll += delta;
					target.Roll = Snap( _rawRoll );
					target.Apply();
					SyncSettings();
				}
			}
		}
	}

	float _rawRoll;

	static float Snap( float roll )
	{
		if ( Gizmo.Settings.SnapToAngles != Gizmo.IsCtrlPressed && Gizmo.Settings.AngleSpacing > 0 )
			roll = MathF.Round( roll / Gizmo.Settings.AngleSpacing ) * Gizmo.Settings.AngleSpacing;
		return (roll % 360 + 540) % 360 - 180;
	}

	void BeginHandleEdit( string title )
	{
		if ( _undo is not null ) return;
		_rawRoll = _target.Roll;
		_target.BeginEdit();
		_undo = Undo( title );
	}
}
