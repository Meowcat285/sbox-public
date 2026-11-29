using Editor.MeshEditor;

namespace Editor;

/// <summary>
/// Paints tile sets onto mesh faces, as Hammer's tile editor. Click or drag over faces to paint the current set;
/// each face takes a tile that fits its edges, turned to fit and picked by weight, and one of its variants. Ctrl
/// erases, Shift fills the flat region under the cursor, Alt picks a face to show its numbers. The tiles go under a
/// "Tiles" child of the mesh object, and what was painted is kept in its <see cref="MeshTiles"/>.
/// </summary>
[EditorTool( "tools.tile-tool" )]
[Title( "Tiles" )]
[Icon( "grid_view" )]
[Alias( "tiletool" )]
[Group( "Scene" )]
public sealed class TileTool : EditorTool
{
	/// <summary>
	/// The set the next stroke paints, and the picked face's numbers.
	/// </summary>
	public sealed class Settings
	{
		[Property] public TileSet Set { get; set; }
		/// <summary>The choices painted faces take for the set's options, by name.</summary>
		[Property] public Dictionary<string, string> Options { get; set; } = [];
		[Property, Title( "Region Angle" ), Range( 0, 180 ), Step( 1 )] public float RegionAngle { get; set; } = 10;
		[Property, Step( 1 )] public int Tile { get; set; } = -1;
		[Property, Step( 1 )] public int Variant { get; set; } = -1;
		[Property, Range( 0, 3 ), Step( 1 )] public int Rotation { get; set; }
		[Property, Step( 1 )] public int Seed { get; set; }
	}

	static readonly Settings Current = new();
	static readonly Random Seeds = new();

	MeshComponent _pickedMesh;
	int _pickedFace = -1;
	IDisposable _stroke;
	MeshComponent _strokeMesh;
	bool _erasing;
	bool _syncing;
	Label _info;

	public TileTool()
	{
		AllowGameObjectSelection = false;
	}

	public override Widget CreateToolSidebar()
	{
		var sidebar = new ToolSidebarWidget();
		sidebar.MinimumWidth = 300;
		var so = Current.GetSerialized();
		so.OnPropertyChanged += OnSettingChanged;

		_info = new Label( "" );
		sidebar.Layout.Add( _info );

		var face = sidebar.AddGroup( "Face" );
		// Numbers first, short labels so the fields get the width.
		foreach ( var name in new[] { nameof( Settings.Tile ), nameof( Settings.Variant ), nameof( Settings.Rotation ), nameof( Settings.Seed ) } )
		{
			var row = Layout.Row();
			row.Spacing = 4;
			var label = new Label( name );
			label.FixedWidth = 56;
			row.Add( label );
			row.Add( ControlWidget.Create( so.GetProperty( name ) ), 1 );
			face.Add( row );
		}

		var paint = sidebar.AddGroup( "Paint" );
		paint.Add( ControlSheet.CreateRow( so.GetProperty( nameof( Settings.Set ) ) ) );
		paint.Add( ControlSheet.CreateRow( so.GetProperty( nameof( Settings.Options ) ) ) );
		paint.Add( ControlSheet.CreateRow( so.GetProperty( nameof( Settings.RegionAngle ) ) ) );

		var buttons = Layout.Row();
		buttons.Spacing = 4;
		buttons.Add( new Button( "Reroll" ) { Clicked = () => EditMesh( "Reroll Tiles", ( tiles, faces ) => TilePainting.Reroll( tiles, faces, Seeds ) ) } );
		buttons.Add( new Button( "Turn" ) { Clicked = () => EditMesh( "Turn Tiles", ( tiles, faces ) => TilePainting.Rotate( tiles, faces, 1 ) ) } );
		buttons.Add( new Button( "Rebuild" ) { Clicked = RebuildAll } );
		sidebar.Layout.Add( buttons );

		var help = new Label( "Click or drag over faces to paint.  Ctrl erases.  Shift fills the region within Region Angle.  Alt picks a face.  Reroll and Turn act on the picked face, or its whole mesh with nothing picked.  Tile and Variant -1 pick by the set's rules and weights.  Options are the set's per-face choices (Name = Value); unset ones take the option's first value." );
		help.WordWrap = true;
		help.Color = Theme.TextControl.WithAlpha( 0.6f );
		sidebar.Layout.Add( help );
		sidebar.Layout.AddStretchCell();
		UpdateInfo();
		return sidebar;
	}

	MeshTiles PickedTiles => _pickedMesh.IsValid() ? _pickedMesh.Components.Get<MeshTiles>( FindMode.EverythingInSelf ) : null;

	void UpdateInfo()
	{
		if ( _info is null || !_info.IsValid ) return;
		var tiles = PickedTiles;
		if ( tiles is null ) { _info.Text = Current.Set is null ? "No tile set" : $"{Current.Set.Tiles.Count} tiles"; return; }
		var face = TilePainting.Find( tiles, _pickedFace );
		var set = face is not null && face.Set < tiles.Sets.Count ? tiles.Sets[face.Set] : null;
		_info.Text = face is null ? $"{tiles.Faces.Count} faces painted" : $"Face {_pickedFace}   {set?.ResourceName ?? "missing set"}   {tiles.Faces.Count} painted";
	}

	void SyncSettings()
	{
		var face = PickedTiles is { } tiles ? TilePainting.Find( tiles, _pickedFace ) : null;
		_syncing = true;
		if ( face is not null )
		{
			Current.Tile = face.Tile;
			Current.Variant = face.Variant;
			Current.Rotation = face.Rotation;
			Current.Seed = face.Seed;
			Current.Options = new Dictionary<string, string>( face.Options ?? [] );
		}
		_syncing = false;
		UpdateInfo();
	}

	void OnSettingChanged( SerializedProperty property )
	{
		if ( _syncing ) return;
		if ( property.Name is not (nameof( Settings.Tile ) or nameof( Settings.Variant ) or nameof( Settings.Rotation ) or nameof( Settings.Seed ) or nameof( Settings.Options )) ) return;
		var tiles = PickedTiles;
		var face = tiles is null ? null : TilePainting.Find( tiles, _pickedFace );
		if ( face is null ) return;
		using ( Undo( "Edit Tile", tiles.GameObject ) )
		{
			face.Tile = Current.Tile;
			face.Variant = Current.Variant;
			face.Rotation = Current.Rotation & 3;
			face.Seed = Current.Seed;
			face.Options = new Dictionary<string, string>( Current.Options ?? [] );
			TilePainting.Rebuild( tiles, [_pickedFace] );
		}
		UpdateInfo();
	}

	static IDisposable Undo( string title, GameObject meshObject ) =>
		SceneEditorSession.Active.UndoScope( title ).WithGameObjectChanges( meshObject, GameObjectUndoFlags.All ).Push();

	void EditMesh( string title, Action<MeshTiles, IEnumerable<int>> edit )
	{
		var tiles = PickedTiles;
		if ( tiles is null ) return;
		using ( Undo( title, tiles.GameObject ) )
			edit( tiles, _pickedFace >= 0 ? [_pickedFace] : tiles.Faces.Select( x => x.Index ).ToArray() );
		SyncSettings();
	}

	void RebuildAll()
	{
		using var scope = SceneEditorSession.Active.UndoScope( "Rebuild Tiles" ).WithGameObjectChanges( Scene.GetAllComponents<MeshTiles>().Select( x => x.GameObject ), GameObjectUndoFlags.All ).Push();
		foreach ( var tiles in Scene.GetAllComponents<MeshTiles>().ToArray() ) TilePainting.Rebuild( tiles );
	}

	/// <summary>
	/// The mesh face under the cursor, looking through placed tiles.
	/// </summary>
	MeshFace TraceFace( out Vector3 hitPosition )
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
			if ( result.Component is not MeshComponent component || IsPlacedTile( component.GameObject ) ) continue;
			var face = new MeshFace( component, component.Mesh.TriangleToFace( result.Triangle ) );
			if ( !face.IsValid() ) continue;
			hitPosition = result.HitPosition;
			return face;
		}
		hitPosition = default;
		return default;
	}

	static bool IsPlacedTile( GameObject go )
	{
		for ( var parent = go.Parent; parent.IsValid() && parent.Parent.IsValid(); parent = parent.Parent )
			if ( parent.Parent.Components.Get<MeshTiles>( FindMode.EverythingInSelf ) is { } tiles && tiles.Container == parent ) return true;
		return false;
	}

	public override void OnDisabled()
	{
		base.OnDisabled();
		EndStroke();
	}

	void EndStroke()
	{
		_stroke?.Dispose();
		_stroke = null;
		_strokeMesh = null;
	}

	public override void OnUpdate()
	{
		if ( _pickedMesh is not null && !_pickedMesh.IsValid() ) { _pickedMesh = null; _pickedFace = -1; }
		if ( _stroke is not null && !Gizmo.IsLeftMouseDown ) EndStroke();

		var face = TraceFace( out _ );
		DrawPainted();
		if ( !face.IsValid() ) return;
		DrawFace( face.Component, face.HandleIndex, Gizmo.IsCtrlPressed ? Color.Gray : Color.White );

		if ( Gizmo.WasLeftMousePressed && Gizmo.IsAltPressed )
		{
			_pickedMesh = face.Component;
			_pickedFace = PickedTiles is { } picked && TilePainting.Find( picked, face.HandleIndex ) is not null ? face.HandleIndex : -1;
			SyncSettings();
			return;
		}

		if ( Gizmo.WasLeftMousePressed )
		{
			_erasing = Gizmo.IsCtrlPressed;
			if ( !_erasing && Current.Set is null ) return;
			_strokeMesh = face.Component;
			_stroke = Undo( _erasing ? "Erase Tiles" : "Paint Tiles", face.Component.GameObject );
		}
		if ( _stroke is null || face.Component != _strokeMesh ) return;

		IEnumerable<int> faces = [face.HandleIndex];
		if ( Gizmo.IsShiftPressed )
			faces = VertexPaintEditing.ConnectedFaces( face.Component.Mesh, face.Handle, Current.RegionAngle ).Select( x => x.Index ).ToArray();
		var tiles = face.Component.Components.GetOrCreate<MeshTiles>();
		if ( _erasing ) TilePainting.Erase( tiles, faces );
		else TilePainting.Paint( tiles, Current.Set, faces, Seeds, Current.Options );
		_pickedMesh = face.Component;
		_pickedFace = _erasing ? -1 : face.HandleIndex;
		SyncSettings();
	}

	/// <summary>
	/// Faint outlines round the painted faces of the mesh being worked on.
	/// </summary>
	void DrawPainted()
	{
		var tiles = PickedTiles;
		if ( tiles is null ) return;
		foreach ( var face in tiles.Faces )
			DrawFace( _pickedMesh, face.Index, face.Index == _pickedFace ? Color.White.WithAlpha( 0.8f ) : Color.White.WithAlpha( 0.2f ) );
	}

	static void DrawFace( MeshComponent component, int index, Color color )
	{
		var mesh = component.Mesh;
		var handle = mesh.FaceHandleFromIndex( index );
		if ( !handle.IsValid ) return;
		var corners = mesh.GetFaceVertexPositions( handle, component.WorldTransform ).ToArray();
		using ( Gizmo.Scope( "tile-face" ) )
		{
			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.Color = color;
			for ( int i = 0; i < corners.Length; i++ ) Gizmo.Draw.Line( corners[i], corners[(i + 1) % corners.Length] );
		}
	}
}
