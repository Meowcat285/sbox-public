using System;
using CordonBox = Sandbox.CordonSystem.CordonBox;
using CordonData = Sandbox.CordonSystem.CordonData;

namespace Editor;

/// <summary>
/// Cordons: boxes that limit what the scene editor draws, and optionally what the scene compile includes. Lists the
/// scene's boxes with their sizes; the selected one gets handles in the viewport and number fields here. Every edit is
/// one undo step.
/// </summary>
[Dock( "Editor", "Cordons", "crop_free" )]
public sealed class CordonDock : Widget, EditorEvent.ISceneView
{
	const float SizeWidth = 170;
	const float CenterWidth = 170;

	SceneEditorSession _session;
	CordonBox _selected;
	bool _dirty = true;
	int _hiddenCount, _objectCount;

	readonly Button _toggle;
	readonly Checkbox _compile;
	readonly Label _counts;
	readonly BoxList _list;
	readonly Widget _fields;

	CordonData _dragBefore, _editBefore;
	bool _editing;

	public CordonDock( Widget parent ) : base( parent )
	{
		Layout = Layout.Column();
		MinimumSize = new Vector2( 300, 120 );

		var bar = Layout.AddRow();
		bar.Margin = new Sandbox.UI.Margin( 4, 4 );
		bar.Spacing = 6;

		_toggle = bar.Add( new Button( "Off", "crop_free", this ) { ToolTip = $"Turn the cordon on or off [{EditorShortcuts.GetKeys( "editor.toggle-cordon" )}]" } );
		_toggle.Clicked = () => Edit( s => Cordons.Toggle( s ) );

		var add = bar.Add( new Button( "Add From Selection", "add", this ) { ToolTip = "Add a box around the selected objects and turn the cordon on" } );
		add.Clicked = () => Edit( s =>
		{
			if ( Cordons.BoundsOf( s.Selection.OfType<GameObject>() ) is { } bounds ) _selected = Cordons.Add( s, bounds );
		} );

		_compile = bar.Add( new Checkbox( "Compile Inside", this ) { ToolTip = "While the cordon is on, the scene compile leaves out what's outside every enabled box" } );
		_compile.Toggled = () => Edit( s => Cordons.Change( s, _compile.Value ? "Compile Cordon On" : "Compile Cordon Off", d => d.Compile = _compile.Value ) );

		_counts = bar.Add( new Label( this ) { Color = Theme.TextControl, Alignment = TextFlag.RightCenter }, 1 );

		var header = Layout.AddRow();
		header.Margin = new Sandbox.UI.Margin( 6, 0, 6, 2 );
		header.Add( new Label( "Box", this ) { Color = Theme.TextLight }, 1 );
		header.Add( new Label( "Size", this ) { FixedWidth = SizeWidth, Color = Theme.TextLight } );
		header.Add( new Label( "Center", this ) { FixedWidth = CenterWidth, Color = Theme.TextLight } );

		_list = Layout.Add( new BoxList( this ), 1 );
		_list.ItemSize = new Vector2( 0, Theme.RowHeight );
		_list.ItemSpacing = 0;
		_list.Margin = 0;
		_list.MultiSelect = false;
		_list.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.ControlBackground );
			Paint.DrawRect( _list.LocalRect );
			return false;
		};
		_list.ItemPaint = PaintItem;
		_list.ItemSelected = item => { _selected = item as CordonBox; RebuildFields(); };
		_list.ItemActivated = item => { if ( item is CordonBox box ) _session?.FrameTo( box.Bounds ); };
		_list.ItemContextMenu = item => { if ( item is CordonBox box ) OpenMenu( box ); };

		_fields = Layout.Add( new Widget( this ) );
		_fields.Layout = Layout.Column();
		_fields.Layout.Margin = new Sandbox.UI.Margin( 4 );
	}

	static SceneEditorSession ActiveSession => SceneEditorSession.Active is { IsPlaying: false } session ? session : null;

	CordonSystem System => Cordons.Get( _session?.Scene );

	Func<int> _sceneHash;

	int SceneHash()
	{
		var undo = _session?.UndoSystem;
		return HashCode.Combine( _session, _session?.Scene, undo?.Back.Count, undo?.Back.Count > 0 ? undo.Back.Peek() : null, undo?.Forward.Count );
	}

	[EditorEvent.Frame]
	void Frame()
	{
		if ( !Visible ) return;

		var active = ActiveSession;
		if ( !ReferenceEquals( active, _session ) )
		{
			_session = active;
			_selected = null;
			_dirty = true;
		}

		if ( SetContentHash( _sceneHash ??= SceneHash, 0.2f ) ) _dirty = true;
		if ( _dirty ) Refresh();
	}

	void Edit( Action<SceneEditorSession> edit )
	{
		if ( _session is null ) return;
		using ( _session.Scene.Push() ) edit( _session );
		_dirty = true;
	}

	void Refresh()
	{
		_dirty = false;
		var system = System;
		var data = system?.Data;
		var boxes = data?.Boxes ?? [];
		if ( _selected is not null && !boxes.Contains( _selected ) ) _selected = boxes.FirstOrDefault( x => x.Name == _selected.Name );

		_hiddenCount = 0;
		_objectCount = 0;
		if ( _session?.Scene is { } scene )
		{
			foreach ( var go in scene.GetAllObjects( false ) )
			{
				if ( go is Scene || go.Flags.HasFlag( GameObjectFlags.Hidden ) || go.Components.Count == 0 ) continue;
				_objectCount++;
				if ( system is { IsActive: true } && CordonSystem.HidesObject( go ) ) _hiddenCount++;
			}
		}

		var on = data?.Active == true;
		_toggle.Text = on ? "On" : "Off";
		_toggle.Enabled = _session is not null;
		_compile.Enabled = _session is not null;
		_compile.Value = data?.Compile == true;

		var enabled = boxes.Count( x => x.Enabled );
		_counts.Text = _session is null
			? "No scene open"
			: $"{Count( boxes.Count, "box", "boxes" )}   {enabled} enabled   {(system?.IsActive == true ? $"{_hiddenCount:n0} of {_objectCount:n0} objects outside" : "nothing cordoned")}";

		_list.SetItems( boxes.Cast<object>() );
		if ( _selected is not null ) _list.SelectItem( _selected, skipEvents: true );
		RebuildFields();
		_list.Update();
	}

	static string Count( int n, string one, string many ) => n == 1 ? $"1 {one}" : $"{n} {many}";

	static string Numbers( Vector3 v ) => $"{v.x:0.##}  {v.y:0.##}  {v.z:0.##}";

	void PaintItem( VirtualWidget item )
	{
		if ( item.Object is not CordonBox box ) return;

		var selected = item.Selected || item.Pressed;
		var row = item.Rect;
		row.Left = 0;
		row.Right = _list.Width;

		Paint.ClearPen();
		if ( selected ) { Paint.SetBrush( Theme.TextControl.WithAlpha( 0.16f ) ); Paint.DrawRect( row ); }
		else if ( item.Hovered ) { Paint.SetBrush( Theme.TextControl.WithAlpha( 0.07f ) ); Paint.DrawRect( row ); }
		else if ( item.Row % 2 == 0 ) { Paint.SetBrush( Theme.SurfaceLightBackground.WithAlpha( 0.1f ) ); Paint.DrawRect( row ); }

		var r = item.Rect.Shrink( 6, 0 );
		var center = new Rect( r.Right - CenterWidth, r.Top, CenterWidth, r.Height );
		var size = new Rect( center.Left - SizeWidth, r.Top, SizeWidth, r.Height );
		var name = new Rect( r.Left, r.Top, MathF.Max( 0, size.Left - r.Left - 6 ), r.Height );

		var alpha = box.Enabled ? (selected ? 1.0f : 0.85f) : 0.4f;
		Paint.SetPen( Theme.TextControl.WithAlpha( alpha ) );
		Paint.DrawText( name, box.Enabled ? box.Name : $"{box.Name} (off)", TextFlag.LeftCenter | TextFlag.SingleLine );
		Paint.SetPen( Theme.TextControl.WithAlpha( alpha * 0.8f ) );
		Paint.DrawText( size, Numbers( box.Bounds.Size ), TextFlag.LeftCenter | TextFlag.SingleLine );
		Paint.DrawText( center, Numbers( box.Bounds.Center ), TextFlag.LeftCenter | TextFlag.SingleLine );
	}

	void OpenMenu( CordonBox box )
	{
		var menu = new ContextMenu( this );
		menu.AddOption( box.Enabled ? "Disable" : "Enable", null, () => Edit( s => Cordons.Change( s, box.Enabled ? "Disable Cordon" : "Enable Cordon", _ => box.Enabled = !box.Enabled ) ) );
		menu.AddOption( "Fit To Selection", null, () => Edit( s =>
		{
			if ( Cordons.BoundsOf( s.Selection.OfType<GameObject>() ) is { } bounds ) Cordons.Change( s, "Fit Cordon", _ => box.Bounds = bounds );
		} ) );
		menu.AddOption( "Select Inside", null, () => Edit( s => SelectInside( s, box ) ) );
		menu.AddSeparator();
		menu.AddOption( "Delete", null, () => Edit( s => Cordons.Change( s, "Delete Cordon", d => d.Boxes.Remove( box ) ) ) );
		menu.OpenAtCursor();
	}

	static void SelectInside( SceneEditorSession session, CordonBox box )
	{
		var touching = session.Scene.GetAllObjects( true )
			.Where( go => go is not Scene && !go.Flags.HasFlag( GameObjectFlags.Hidden ) && go.Components.Count > 0 && box.Bounds.Overlaps( go.GetBounds() ) )
			.ToHashSet();

		// The outermost of them: a prop's own children come with it
		var inside = touching.Where( go =>
		{
			for ( var p = go.Parent; p is not null and not Scene; p = p.Parent )
				if ( touching.Contains( p ) ) return false;
			return true;
		} ).ToArray();

		using ( session.UndoScope( "Select Inside Cordon" ).Push() )
		{
			session.Selection.Clear();
			foreach ( var go in inside ) session.Selection.Add( go );
		}
	}

	/// <summary>
	/// Number fields for the selected box. Edits are one undo step each; a field being dragged is one step when it's let go.
	/// </summary>
	void RebuildFields()
	{
		_fields.Layout.Clear( true );
		if ( _selected is null || _session is null ) return;

		var fields = new BoxFields( _selected );
		var so = EditorUtility.GetSerializedObject( fields );
		so.OnPropertyStartEdit = _ => { _editing = true; _editBefore ??= Cordons.Clone( System?.Data ); };
		so.OnPropertyPreChange = _ => _editBefore ??= Cordons.Clone( System?.Data );
		so.OnPropertyChanged = _ =>
		{
			System?.Apply();
			if ( !_editing ) FinishEdit();
		};
		so.OnPropertyFinishEdit = _ => { _editing = false; FinishEdit(); };

		foreach ( var name in new[] { nameof( BoxFields.Name ), nameof( BoxFields.Mins ), nameof( BoxFields.Maxs ) } )
		{
			var row = _fields.Layout.AddRow();
			row.Spacing = 6;
			row.Add( new Label( name, _fields ) { FixedWidth = 60, Color = Theme.TextLight } );
			row.Add( ControlWidget.Create( so.GetProperty( name ) ), 1 );
		}
	}

	void FinishEdit()
	{
		if ( _editBefore is null || _session is null ) return;
		var before = _editBefore;
		_editBefore = null;
		using ( _session.Scene.Push() ) Cordons.Commit( _session, "Edit Cordon", before );
		_list.Update();
	}

	sealed class BoxFields( CordonBox box )
	{
		[Property] public string Name { get => box.Name; set => box.Name = value; }
		[Property] public Vector3 Mins { get => box.Bounds.Mins; set => box.Bounds = new BBox( value, box.Bounds.Maxs ); }
		[Property] public Vector3 Maxs { get => box.Bounds.Maxs; set => box.Bounds = new BBox( box.Bounds.Mins, value ); }
	}

	/// <summary>
	/// Draw the boxes in the viewport: enabled ones light grey, disabled ones faint, and handles on the selected one.
	/// </summary>
	void EditorEvent.ISceneView.DrawGizmos( Scene scene )
	{
		if ( _session is null || scene != _session.Scene || System is not { } system ) return;

		using var scope = Gizmo.Scope( "cordons", Transform.Zero );
		var on = system.Data.Active;
		foreach ( var box in system.Data.Boxes )
		{
			if ( box == _selected ) continue;
			Gizmo.Draw.Color = Color.White.WithAlpha( box.Enabled && on ? 0.7f : 0.2f );
			Gizmo.Draw.LineBBox( box.Bounds );
		}

		if ( _selected is null || !system.Data.Boxes.Contains( _selected ) ) return;

		Gizmo.Draw.Color = Color.White.WithAlpha( _selected.Enabled && on ? 1.0f : 0.4f );
		if ( Gizmo.Control.BoundingBox( "cordon", _selected.Bounds, out var bounds, out var pressed ) )
		{
			_dragBefore ??= Cordons.Clone( system.Data );
			_selected.Bounds = bounds;
			system.Apply();
		}

		if ( !pressed && _dragBefore is not null )
		{
			var before = _dragBefore;
			_dragBefore = null;
			using ( _session.Scene.Push() ) Cordons.Commit( _session, "Resize Cordon", before );
			_dirty = true;
		}
	}

	sealed class BoxList( CordonDock dock ) : ListView( dock )
	{
	}
}
