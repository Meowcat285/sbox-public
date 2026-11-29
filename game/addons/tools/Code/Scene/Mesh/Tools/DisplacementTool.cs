using HalfEdgeMesh;

namespace Editor.MeshEditor;

/// <summary>
/// Sculpt and displace mesh vertices.
/// </summary>
[Title( "Displacement Tool" )]
[Icon( "meshtools/sub-tools/displacement_tool.png" )]
[Alias( "tools.displacement-tool" )]
[Group( "7" )]
public partial class DisplacementTool( MeshTool tool ) : EditorTool
{
	protected MeshTool Tool { get; private init; } = tool;

	public enum NormalMode
	{
		/// <summary>
		/// Average of the surface normals inside the brush radius.
		/// </summary>
		[Icon( "auto_awesome" )] Average,
		/// <summary>
		/// Normal sampled at the stroke start, stays fixed for the whole stroke.
		/// </summary>
		[Icon( "push_pin" )] MouseDown,
		/// <summary>
		/// World-space X axis.
		/// </summary>
		[Icon( "arrow_forward" )] X,
		/// <summary>
		/// World-space Y axis.
		/// </summary>
		[Icon( "arrow_upward" )] Y,
		/// <summary>
		/// World-space Z (up axis).
		/// </summary>
		[Icon( "vertical_align_top" )] Z,
	}

	enum DisplaceLimitMode
	{
		[Icon( "public" )] Everything,
		[Icon( "category" )] Objects,
		[Icon( "square" )] Faces,
		[Icon( "fiber_manual_record" )] Vertices
	}

	[WideMode]
	DisplaceLimitMode LimitMode
	{
		get => _limitMode;
		set { _limitMode = value; RebuildSelection(); }
	}
	DisplaceLimitMode _limitMode = DisplaceLimitMode.Objects;

	[WideMode] SculptMode Mode { get; set; } = SculptMode.Raise;
	[WideMode] SculptFlattenMode FlattenSubMode { get; set; } = SculptFlattenMode.Center;
	[WideMode] NormalMode NormalDir { get; set; } = NormalMode.Average;

	[WideMode, Range( 10, 1000 )] float Radius { get; set; } = 50;
	[WideMode, Range( 0, 1 )] float Strength { get; set; } = 0.5f;
	[WideMode, Range( 0, 1 )] float Hardness { get; set; } = 0.5f;

	/// <summary>
	/// How the brush's weight falls from the Hardness ring to the edge.
	/// </summary>
	[WideMode] SculptFalloff Falloff { get; set; } = SculptFalloff.Linear;

	/// <summary>
	/// World units per noise feature for the Noise mode.
	/// </summary>
	[WideMode, Range( 1, 512 )] float NoiseScale { get; set; } = DisplacementEditing.DefaultNoiseScale;

	[Description( "When enabled the brush radius scales with camera distance so the brush covers a constant screen size." )]
	bool ScaleWithDistance { get; set; } = false;

	const float BrushReferenceDistance = 500f;

	bool PaintBackfacing { get; set; } = false;
	bool ShowVerts { get; set; } = true;

	readonly HashSet<MeshComponent> _selectedMeshes = [];
	readonly HashSet<int> _allowedVertexIndices = [];

	readonly SculptStroke _stroke = new();
	bool _stroking;

	/// <summary>
	/// Each mesh's vertex positions before its first stroke since the tool opened, for Erase.
	/// </summary>
	readonly Dictionary<MeshComponent, Dictionary<int, Vector3>> _basePositions = [];

	PolygonMesh _activeMesh;
	MeshComponent _activeComponent;

	Vector3 _lastCheckedPos;
	float _distanceSinceLastDrop;
	Vector3 _lastHitPos;
	Vector3 _lastHitNormal;

	Vector3 _lastDisplaceNormal;
	Vector2? _cursorLockPosition;

	Vector3 _strokeNormal;
	Vector3 _moveLastHitPos;

	const float DropSpacing = 8.0f;
	IDisposable _undoScope;

	/// <summary>
	/// Brush radius in world units. When <see cref="ScaleWithDistance"/> is enabled the
	/// radius scales with camera distance so the brush covers a constant screen size.
	/// </summary>
	float GetWorldRadius( Vector3 position )
	{
		if ( !ScaleWithDistance )
			return Radius;

		var distance = MathF.Max( Gizmo.Camera.Position.Distance( position ), 1f );
		return Radius * (distance / BrushReferenceDistance);
	}

	public override void OnEnabled()
	{
		RebuildSelection();
	}
	public override void OnSelectionChanged() => RebuildSelection();


	void RebuildSelection()
	{
		_selectedMeshes.Clear();
		_allowedVertexIndices.Clear();

		switch ( LimitMode )
		{
			case DisplaceLimitMode.Everything:
				break;

			case DisplaceLimitMode.Objects:
				_selectedMeshes.UnionWith( Selection
				.OfType<GameObject>()
				.Select( go => go.GetComponent<MeshComponent>() )
				.Where( mc => mc.IsValid() ) );

				foreach ( var face in SelectionTool.GetAllSelected<MeshFace>() )
					if ( face.IsValid() ) _selectedMeshes.Add( face.Component );

				foreach ( var edge in SelectionTool.GetAllSelected<MeshEdge>() )
					if ( edge.IsValid() ) _selectedMeshes.Add( edge.Component );

				foreach ( var vert in SelectionTool.GetAllSelected<MeshVertex>() )
					if ( vert.IsValid() ) _selectedMeshes.Add( vert.Component );
				break;

			case DisplaceLimitMode.Faces:
				foreach ( var face in SelectionTool.GetAllSelected<MeshFace>() )
				{
					if ( !face.IsValid() ) continue;
					face.Component.Mesh.GetVerticesConnectedToFace( face.Handle, out var vertices );
					if ( vertices != null )
						foreach ( var v in vertices )
							if ( v.IsValid ) _allowedVertexIndices.Add( v.Index );
				}
				break;

			case DisplaceLimitMode.Vertices:
				foreach ( var vert in SelectionTool.GetAllSelected<MeshVertex>() )
					if ( vert.IsValid() ) _allowedVertexIndices.Add( vert.Handle.Index );
				break;
		}
	}


	public override void OnUpdate()
	{
		if ( LimitMode != DisplaceLimitMode.Everything && Gizmo.IsShiftPressed && Gizmo.WasRightMousePressed )
		{
			var addFace = MeshTrace.TraceFace( out _ );
			if ( addFace.IsValid() )
			{
				var component = addFace.Component;
				var addMesh = component.Mesh;

				switch ( LimitMode )
				{
					case DisplaceLimitMode.Objects:
						_selectedMeshes.Add( component );
						Selection.Add( component.GameObject );
						break;

					case DisplaceLimitMode.Faces:
						addMesh.GetVerticesConnectedToFace( addFace.Handle, out var verts );
						if ( verts != null )
							foreach ( var v in verts )
								if ( v.IsValid ) _allowedVertexIndices.Add( v.Index );
						SelectionTool.AddToPreviousSelections( addFace );
						break;
				}
			}
			return;
		}

		var face = LimitMode != DisplaceLimitMode.Everything
		? TraceSelectedFace( out var hitPosition )
		: MeshTrace.TraceFace( out hitPosition );

		if ( !face.IsValid() )
			return;

		var mesh = face.Component.Mesh;
		mesh.ComputeFaceNormal( face.Handle, out var faceNormal );

		if ( Application.MouseButtons.HasFlag( MouseButtons.Middle ) )
		{
			_cursorLockPosition ??= Application.UnscaledCursorPosition;
			var d = Application.UnscaledCursorPosition - _cursorLockPosition.Value;

			if ( Gizmo.IsShiftPressed )
				Radius = (Radius + d.x * 0.25f).Clamp( 10, 1000 );
			else if ( Gizmo.IsCtrlPressed )
			{
				Strength = (Strength - d.y * 0.002f).Clamp( 0, 1 );
				Hardness = (Hardness + d.x * 0.002f).Clamp( 0, 1 );
			}

			Application.UnscaledCursorPosition = _cursorLockPosition.Value;
			SceneOverlay.Parent.Cursor = CursorShape.Blank;

			DrawBrushAdjustText();
			DrawBrush( _lastHitPos, _lastHitNormal, mesh );
			return;
		}
		else
		{
			if ( _cursorLockPosition.HasValue )
				SceneOverlay.Parent.Cursor = CursorShape.None;
			_cursorLockPosition = null;
		}

		_lastHitPos = hitPosition;
		_lastHitNormal = faceNormal;

		var strokeNormalSafe = _strokeNormal.LengthSquared > 0.001f ? _strokeNormal : faceNormal;
		_lastDisplaceNormal = NormalDir switch
		{
			NormalMode.Average => ComputeAverageNormalInRadius( mesh, hitPosition ),
			NormalMode.MouseDown => strokeNormalSafe,
			NormalMode.X => (mesh.Transform.Rotation.Inverse * Vector3.Right).Normal,
			NormalMode.Y => (mesh.Transform.Rotation.Inverse * Vector3.Forward).Normal,
			NormalMode.Z => (mesh.Transform.Rotation.Inverse * Vector3.Up).Normal,
			_ => faceNormal,
		};

		if ( Gizmo.WasLeftMousePressed )
			BeginStroke( face.Component, hitPosition, faceNormal );

		if ( _stroking && Gizmo.WasLeftMouseReleased )
			EndStroke();

		if ( _activeMesh != null && mesh != _activeMesh )
			return;

		if ( !Gizmo.IsLeftMouseDown )
		{
			DrawBrush( hitPosition, faceNormal, mesh );
			return;
		}

		var frameDist = hitPosition.Distance( _lastCheckedPos );
		_distanceSinceLastDrop += frameDist;
		_lastCheckedPos = hitPosition;

		if ( !Gizmo.WasLeftMousePressed && _distanceSinceLastDrop < DropSpacing && Mode != SculptMode.Move )
		{
			DrawBrush( hitPosition, faceNormal, mesh );
			return;
		}

		_distanceSinceLastDrop = 0f;
		ApplyDisplacement( hitPosition, faceNormal );
		DrawBrush( hitPosition, faceNormal, mesh );
	}


	MeshFace TraceSelectedFace( out Vector3 hitPosition )
	{
		var ray = Gizmo.CurrentRay;
		var depth = Gizmo.RayDepth;

		for ( int i = 0; i < 32 && depth > 0f; i++ )
		{
			var result = MeshTrace.Ray( ray, depth ).Run();
			if ( !result.Hit ) break;

			var advance = result.Distance + 0.01f;
			ray = new Ray( ray.Project( advance ), ray.Forward );
			depth -= advance;

			if ( result.Component is not MeshComponent component ) continue;

			var f = new MeshFace( component, component.Mesh.TriangleToFace( result.Triangle ) );
			if ( f.IsValid() && IsFaceAllowed( f ) )
			{
				hitPosition = result.HitPosition;
				return f;
			}
		}

		hitPosition = default;
		return default;
	}

	bool IsFaceAllowed( MeshFace face )
	{
		return LimitMode switch
		{
			DisplaceLimitMode.Everything => true,
			DisplaceLimitMode.Objects => _selectedMeshes.Contains( face.Component ),
			_ => HasAllowedVertex( face )
		};
	}

	bool HasAllowedVertex( MeshFace face )
	{
		face.Component.Mesh.GetVerticesConnectedToFace( face.Handle, out var vertices );
		return vertices?.Any( v => _allowedVertexIndices.Contains( v.Index ) ) ?? false;
	}

	bool IsVertexAllowed( VertexHandle vertex )
	{
		return LimitMode switch
		{
			DisplaceLimitMode.Everything => true,
			DisplaceLimitMode.Objects => true,
			_ => _allowedVertexIndices.Contains( vertex.Index )
		};
	}


	void BeginStroke( MeshComponent component, Vector3 hitWorldPos, Vector3 hitLocalNormal )
	{
		_activeComponent = component;
		_activeMesh = component.Mesh;

		_undoScope ??= SceneEditorSession.Active
		.UndoScope( "Displacement Stroke" )
		.WithComponentChanges( component )
		.Push();

		if ( !_basePositions.TryGetValue( component, out var basePositions ) || basePositions.Count != _activeMesh.VertexHandles.Count() )
		{
			basePositions = new Dictionary<int, Vector3>();
			foreach ( var vertex in _activeMesh.VertexHandles )
				basePositions[vertex.Index] = _activeMesh.GetVertexPosition( vertex );
			_basePositions[component] = basePositions;
		}

		_stroke.Begin( _activeMesh, hitWorldPos, hitLocalNormal, basePositions );
		_stroking = true;

		_strokeNormal = hitLocalNormal;
		_moveLastHitPos = hitWorldPos;

		_lastCheckedPos = hitWorldPos;
		_distanceSinceLastDrop = 0f;
	}

	void EndStroke()
	{
		_stroking = false;
		_activeMesh = null;
		_activeComponent = null;

		_undoScope?.Dispose();
		_undoScope = null;
	}


	void ApplyDisplacement( Vector3 hitWorldPos, Vector3 hitLocalNormal )
	{
		if ( _activeMesh == null || !_stroking )
			return;

		var mesh = _activeMesh;
		var mode = Mode;
		var invert = Gizmo.IsCtrlPressed;

		if ( Gizmo.IsShiftPressed )
		{
			mode = SculptMode.Smooth;
			invert = false;
		}

		var localMoveDelta = Vector3.Zero;
		if ( mode == SculptMode.Move )
		{
			var movePlane = new Plane( _moveLastHitPos, Gizmo.Camera.Rotation.Forward );
			if ( movePlane.TryTrace( Gizmo.CurrentRay, out var worldPos, true ) )
			{
				localMoveDelta = mesh.Transform.PointToLocal( worldPos ) - mesh.Transform.PointToLocal( _moveLastHitPos );
				_moveLastHitPos = worldPos;
			}
		}

		var brush = new SculptBrush
		{
			Mode = mode,
			Falloff = Falloff,
			FlattenMode = FlattenSubMode,
			Radius = GetWorldRadius( hitWorldPos ),
			Strength = Strength,
			Hardness = Hardness,
			Invert = invert,
			PaintBackfacing = PaintBackfacing,
			NoiseScale = NoiseScale,
		};

		var allowed = LimitMode is DisplaceLimitMode.Faces or DisplaceLimitMode.Vertices ? _allowedVertexIndices : null;
		_stroke.Dab( brush, hitWorldPos, GetDisplacementNormal( mesh, hitWorldPos, hitLocalNormal ), hitLocalNormal, localMoveDelta, allowed );
	}

	Vector3 GetDisplacementNormal( PolygonMesh mesh, Vector3 hitWorldPos, Vector3 hitLocalNormal )
	{
		return NormalDir switch
		{
			NormalMode.Average => ComputeAverageNormalInRadius( mesh, hitWorldPos ),
			NormalMode.MouseDown => _strokeNormal,
			NormalMode.X => (mesh.Transform.Rotation.Inverse * Vector3.Right).Normal,
			NormalMode.Y => (mesh.Transform.Rotation.Inverse * Vector3.Forward).Normal,
			NormalMode.Z => (mesh.Transform.Rotation.Inverse * Vector3.Up).Normal,
			_ => hitLocalNormal,
		};
	}

	Vector3 ComputeAverageNormalInRadius( PolygonMesh mesh, Vector3 hitWorldPos )
		=> DisplacementEditing.AverageNormal( mesh, hitWorldPos, GetWorldRadius( hitWorldPos ) );

	void DrawBrush( Vector3 position, Vector3 normal, PolygonMesh mesh = null )
	{
		var brushColor = GetBrushColor();
		var worldRadius = GetWorldRadius( position );
		var sections = (int)(MathF.Sqrt( worldRadius ) * 5.0f).Clamp( 16, 64 );

		var scopeRot = Rotation.LookAt( normal );
		var dispNormal = _lastDisplaceNormal.LengthSquared > 0.001f ? _lastDisplaceNormal : normal;
		var arrowDir = scopeRot.Inverse * dispNormal;
		using ( Gizmo.Scope( "DisplacementBrush", position, scopeRot ) )
		{
			var length = MathX.LerpTo( 25f * 0.75f, 25f * 2f, Strength );

			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.Color = brushColor;
			Gizmo.Draw.LineThickness = 4;
			Gizmo.Draw.Line( Vector3.Zero, arrowDir * length );
			Gizmo.Draw.SolidSphere( arrowDir * length, 2 );
			Gizmo.Draw.LineCircle( Vector3.Zero, worldRadius, 32, sections: sections );

			Gizmo.Draw.LineThickness = 1;
			Gizmo.Draw.Color = brushColor.WithAlpha( 0.4f );
			Gizmo.Draw.LineCircle( Vector3.Zero, worldRadius * Hardness, 32, sections: sections );
		}

		if ( ShowVerts && mesh is not null )
			DrawVertexIndicators( position, mesh );
	}

	Color GetBrushColor()
	{
		if ( Gizmo.IsShiftPressed )
			return Color.Cyan;

		var effectiveMode = Mode;
		if ( Gizmo.IsCtrlPressed && (Mode == SculptMode.Raise || Mode == SculptMode.Lower) )
			effectiveMode = Mode == SculptMode.Raise ? SculptMode.Lower : SculptMode.Raise;

		return effectiveMode switch
		{
			SculptMode.Raise => Color.Green,
			SculptMode.Lower => Color.Red,
			SculptMode.Smooth => Color.Cyan,
			SculptMode.Flatten => Color.Yellow,
			SculptMode.Pinch => Gizmo.IsCtrlPressed ? new Color( 0.4f, 0.8f, 1f ) : new Color( 0.7f, 0.3f, 1f ),
			SculptMode.Move => new Color( 1f, 0.6f, 0.1f ),
			SculptMode.Inflate => Gizmo.IsCtrlPressed ? Color.Red : Color.Green,
			SculptMode.Clay => new Color( 0.8f, 0.6f, 0.4f ),
			SculptMode.Noise => Color.Gray,
			SculptMode.Erode => new Color( 0.6f, 0.4f, 0.2f ),
			SculptMode.Erase => Color.White,
			_ => Color.White,
		};
	}

	void DrawBrushAdjustText()
	{
		var textScope = new TextRendering.Scope
		{
			TextColor = Color.White,
			FontSize = 16 * Gizmo.Settings.GizmoScale * Application.DpiScale,
			FontName = "Roboto Mono",
			FontWeight = 600,
			LineHeight = 1,
			Outline = new TextRendering.Outline() { Color = Color.Black, Enabled = true, Size = 3 }
		};

		var offset = Vector2.Up * 24;

		if ( Gizmo.IsShiftPressed )
		{
			textScope.Text = $"Radius: {Radius:0.#}";
			Gizmo.Draw.ScreenText( textScope, _lastHitPos, offset );
		}
		else if ( Gizmo.IsCtrlPressed )
		{
			textScope.Text = $"Strength: {Strength:0.##}";
			Gizmo.Draw.ScreenText( textScope, _lastHitPos, offset + Vector2.Up * 18 );

			textScope.Text = $"Hardness: {Hardness:0.##}";
			Gizmo.Draw.ScreenText( textScope, _lastHitPos, offset );
		}
	}

	void DrawVertexIndicators( Vector3 brushWorldPos, PolygonMesh mesh )
	{
		var indicatorRadius = GetWorldRadius( brushWorldPos ) * 2f;
		var radiusSq = indicatorRadius * indicatorRadius;

		using ( Gizmo.Scope( "VertexIndicators" ) )
		{
			Gizmo.Draw.IgnoreDepth = true;

			foreach ( var vertex in mesh.VertexHandles )
			{
				if ( !IsVertexAllowed( vertex ) ) continue;

				var worldPos = mesh.Transform.PointToWorld( mesh.GetVertexPosition( vertex ) );
				if ( (worldPos - brushWorldPos).LengthSquared > radiusSq ) continue;

				Gizmo.Draw.Color = Color.White.WithAlpha( 0.7f );
				Gizmo.Draw.Sprite( worldPos, 6f, null, false );
			}
		}
	}
}
