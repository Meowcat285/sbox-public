using System;

namespace Editor;

/// <summary>
/// Auto Groups: the scene's objects grouped by what they hold (<see cref="AutoGroups"/>), with how many are hidden and
/// locked. Each row hides or shows, locks or unlocks, or selects its group, as one undo step. Double-click selects.
/// </summary>
[Dock( "Editor", "Auto Groups", "layers" )]
public sealed class AutoGroupsDock : Widget
{
	const float CountWidth = 60;
	const float ActionWidth = 54;

	enum RowAction { Hide, Lock, Select }

	sealed class Row
	{
		public AutoGroups.Group Group;
		public List<GameObject> Members = new();
		public int Hidden, Locked;
	}

	SceneEditorSession _session;
	readonly List<Row> _rows = AutoGroups.All.Select( x => new Row { Group = x } ).ToList();
	bool _dirty = true;

	readonly Label _counts;
	readonly GroupList _list;

	public AutoGroupsDock( Widget parent ) : base( parent )
	{
		Layout = Layout.Column();
		MinimumSize = new Vector2( 300, 120 );

		var bar = Layout.AddRow();
		bar.Margin = new Sandbox.UI.Margin( 4, 4 );
		bar.Spacing = 6;
		_counts = bar.Add( new Label( this ) { Color = Theme.TextControl }, 1 );
		var unlock = bar.Add( new Button( "Unlock All", "lock_open", this ) { ToolTip = $"Unlock every object [{EditorShortcuts.GetKeys( "editor.unlock-all" )}]" } );
		unlock.Clicked = () => { AutoGroups.UnlockAll(); _dirty = true; };

		var header = Layout.AddRow();
		header.Margin = new Sandbox.UI.Margin( 6, 0, 6, 2 );
		header.Add( new Label( "Group", this ) { Color = Theme.TextLight }, 1 );
		foreach ( var title in new[] { "Objects", "Hidden", "Locked" } )
			header.Add( new Label( title, this ) { FixedWidth = CountWidth, Alignment = TextFlag.RightCenter, Color = Theme.TextLight } );
		header.Add( new Widget( this ) { FixedWidth = ActionWidth * 3 } );

		_list = Layout.Add( new GroupList( this ), 1 );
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
		_list.ItemActivated = item => { if ( item is Row row ) Run( row, RowAction.Select ); };
	}

	static SceneEditorSession ActiveSession => SceneEditorSession.Active is { IsPlaying: false } session ? session : null;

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
			_dirty = true;
		}

		if ( SetContentHash( _sceneHash ??= SceneHash, 0.3f ) ) _dirty = true;
		if ( _dirty ) Refresh();
	}

	void Refresh()
	{
		_dirty = false;
		var objects = AutoGroups.Objects( _session?.Scene ).ToList();
		foreach ( var row in _rows )
		{
			row.Members = objects.Where( row.Group.Contains ).ToList();
			row.Hidden = row.Members.Count( x => x.Tags.Has( AutoGroups.HiddenTag ) );
			row.Locked = row.Members.Count( AutoGroups.IsLocked );
		}

		_counts.Text = _session is null
			? "No scene open"
			: $"{objects.Count:n0} objects   {objects.Count( x => x.Tags.Has( AutoGroups.HiddenTag ) ):n0} hidden   {objects.Count( AutoGroups.IsLocked ):n0} locked";

		_list.SetItems( _rows.Where( x => x.Members.Count > 0 ).Cast<object>() );
		_list.Update();
	}

	void Run( Row row, RowAction action )
	{
		if ( _session is null || row.Members.Count == 0 ) return;

		switch ( action )
		{
			case RowAction.Hide:
				var hide = row.Hidden < row.Members.Count;
				AutoGroups.SetTag( _session, row.Members, AutoGroups.HiddenTag, hide, $"{(hide ? "Hide" : "Show")} {row.Group.Name}" );
				break;
			case RowAction.Lock:
				var lockAll = row.Locked < row.Members.Count;
				AutoGroups.SetTag( _session, row.Members, AutoGroups.LockedTag, lockAll, $"{(lockAll ? "Lock" : "Unlock")} {row.Group.Name}" );
				break;
			case RowAction.Select:
				using ( _session.Scene.Push() )
				using ( _session.UndoScope( $"Select {row.Group.Name}" ).Push() )
				{
					_session.Selection.Clear();
					foreach ( var go in row.Members ) _session.Selection.Add( go );
				}
				break;
		}

		_dirty = true;
	}

	static string ActionLabel( Row row, RowAction action ) => action switch
	{
		RowAction.Hide => row.Hidden < row.Members.Count ? "Hide" : "Show",
		RowAction.Lock => row.Locked < row.Members.Count ? "Lock" : "Unlock",
		_ => "Select"
	};

	static Rect ActionRect( Rect row, RowAction action )
	{
		var r = row.Shrink( 6, 0 );
		return new Rect( r.Right - ActionWidth * (3 - (int)action), r.Top, ActionWidth, r.Height );
	}

	void PaintItem( VirtualWidget item )
	{
		if ( item.Object is not Row row ) return;

		var line = item.Rect;
		line.Left = 0;
		line.Right = _list.Width;
		Paint.ClearPen();
		if ( item.Hovered ) { Paint.SetBrush( Theme.TextControl.WithAlpha( 0.07f ) ); Paint.DrawRect( line ); }
		else if ( item.Row % 2 == 0 ) { Paint.SetBrush( Theme.SurfaceLightBackground.WithAlpha( 0.1f ) ); Paint.DrawRect( line ); }

		var r = item.Rect.Shrink( 6, 0 );
		var actions = ActionRect( item.Rect, RowAction.Hide ).Left;
		var counts = new[] { row.Members.Count, row.Hidden, row.Locked };
		var right = actions;
		for ( var i = counts.Length - 1; i >= 0; i-- )
		{
			var cell = new Rect( right - CountWidth, r.Top, CountWidth, r.Height );
			Paint.SetPen( Theme.TextControl.WithAlpha( counts[i] == 0 && i > 0 ? 0.35f : 0.85f ) );
			Paint.DrawText( cell, $"{counts[i]:n0}", TextFlag.RightCenter | TextFlag.SingleLine );
			right = cell.Left;
		}

		var allHidden = row.Hidden == row.Members.Count;
		Paint.SetPen( Theme.TextControl.WithAlpha( allHidden ? 0.45f : 0.85f ) );
		Paint.DrawText( new Rect( r.Left, r.Top, MathF.Max( 0, right - r.Left - 6 ), r.Height ), row.Group.Name, TextFlag.LeftCenter | TextFlag.SingleLine );

		var cursor = _list.FromScreen( Application.CursorPosition );
		foreach ( var action in Enum.GetValues<RowAction>() )
		{
			var rect = ActionRect( item.Rect, action );
			var over = item.Hovered && rect.IsInside( cursor );
			Paint.SetPen( Theme.TextControl.WithAlpha( over ? 1.0f : 0.6f ) );
			Paint.DrawText( rect, ActionLabel( row, action ), TextFlag.RightCenter | TextFlag.SingleLine );
		}
	}

	sealed class GroupList( AutoGroupsDock dock ) : ListView( dock )
	{
		protected override bool OnItemPressed( VirtualWidget pressedItem, MouseEvent e )
		{
			if ( pressedItem.Object is not Row row ) return true;
			foreach ( var action in Enum.GetValues<RowAction>() )
			{
				if ( !ActionRect( pressedItem.Rect, action ).IsInside( e.LocalPosition ) ) continue;
				dock.Run( row, action );
				return false;
			}
			return true;
		}
	}
}
