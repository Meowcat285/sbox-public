using Sandbox.Rendering;
using Sandbox.Utility;
using System.Buffers;
using System.Threading;

namespace Sandbox;

public sealed partial class CameraComponent : Component, Component.ExecuteInEditor
{
	readonly record struct CommandListEntry( int Priority, CommandList List );

	// A registration as a frame draws it: the list and its flags when the frame was prepared
	readonly record struct TakenCommandList( CommandList List, CommandList.Flag Flags );

	// Stage hooks run on render worker threads, and one camera can be rendering several views at
	// once (a planar reflection or refraction capture drawn with the viewing camera). The registrations
	// the game edits are copied, with each list's flags, when the camera is prepared for a frame
	// (TakeCommandLists), with nothing drawing it; the frame's stages read only that copy, so an
	// update that adds or removes a list, or changes its flags, while the render thread draws the
	// previous frame changes the next frame, not that one.
	readonly Lock _commandListLock = new();
	readonly Dictionary<Stage, List<CommandListEntry>> commandlists = new();
	readonly Dictionary<Stage, List<TakenCommandList>> takenCommandLists = new();
	bool _commandListsTaken;

	/// <summary>
	/// Add a command list to the render
	/// </summary>
	public void AddCommandList( CommandList buffer, Stage stage, int order = 0 )
	{
		lock ( _commandListLock )
		{
			if ( !commandlists.TryGetValue( stage, out var list ) )
			{
				list = new List<CommandListEntry>();
				commandlists[stage] = list;
			}

			// Keep render workers read-only, and preserve registration order for equal priorities.
			var index = list.Count;
			while ( index > 0 && list[index - 1].Priority > order )
				index--;

			list.Insert( index, new CommandListEntry( order, buffer ) );
		}
	}

	/// <summary>
	/// Remove an entry
	/// </summary>
	public void RemoveCommandList( CommandList buffer, Stage stage )
	{
		lock ( _commandListLock )
		{
			if ( !commandlists.TryGetValue( stage, out var list ) )
				return;

			RemoveCommandListEntries( list, buffer );
		}
	}

	/// <summary>
	/// Remove an entry
	/// </summary>
	public void RemoveCommandList( CommandList buffer )
	{
		lock ( _commandListLock )
		{
			foreach ( var list in commandlists.Values )
			{
				RemoveCommandListEntries( list, buffer );
			}
		}
	}

	/// <summary>
	/// Remove matching registrations without allocating a capturing predicate. Caller holds the lock.
	/// </summary>
	private static void RemoveCommandListEntries( List<CommandListEntry> list, CommandList buffer )
	{
		for ( var i = list.Count - 1; i >= 0; i-- )
		{
			if ( list[i].List == buffer )
				list.RemoveAt( i );
		}
	}

	/// <summary>
	/// Remove all entries in this stage
	/// </summary>
	public void ClearCommandLists( Stage stage )
	{
		lock ( _commandListLock )
		{
			// Retain capacity for callers that clear and rebuild registrations every frame.
			if ( commandlists.TryGetValue( stage, out var list ) )
				list.Clear();
		}
	}

	/// <summary>
	/// Remove all command list registrations.
	/// </summary>
	public void ClearCommandLists()
	{
		lock ( _commandListLock )
		{
			foreach ( var list in commandlists.Values )
				list.Clear();
		}
	}

	/// <summary>
	/// Whether any command list is registered at <paramref name="stage"/>.
	/// </summary>
	internal bool HasCommandLists( Stage stage )
	{
		if ( _commandListsTaken )
			return takenCommandLists.TryGetValue( stage, out var taken ) && taken.Count > 0;

		lock ( _commandListLock )
			return commandlists.TryGetValue( stage, out var list ) && list.Count > 0;
	}

	/// <summary>
	/// Copy the registrations, in order and with each list's flags, for the frame being prepared: what its stages run
	/// (<see cref="ExecuteCommandLists"/>, <see cref="HasCommandLists"/>). On the main thread outside a drawing block, only
	/// while the render thread isn't drawing a frame (which reads the last copy); otherwise the last copy stays.
	/// </summary>
	internal void TakeCommandLists()
	{
		if ( !ThreadSafe.IsMainThread || ThreadSafe.IsRenderThread || Graphics.IsActive || RenderSync.RenderThreadDrawing ) return;

		lock ( _commandListLock )
		{
			foreach ( var (stage, list) in commandlists )
			{
				if ( !takenCommandLists.TryGetValue( stage, out var taken ) )
				{
					taken = new List<TakenCommandList>( list.Count );
					takenCommandLists[stage] = taken;
				}

				taken.Clear();
				foreach ( var entry in list )
					taken.Add( new TakenCommandList( entry.List, entry.List.Flags ) );
			}
		}

		_commandListsTaken = true;
	}

	/// <summary>
	/// When nothing would draw at <paramref name="stage"/> (no command list there, and nothing that reacts to render stages
	/// draws there), say so and leave done what running it would have: then the stage isn't run. On the render thread.
	/// </summary>
	bool TrySkipStage( Stage stage )
	{
		if ( MayDrawAt( stage ) ) return false;
		Scene.RenderThreadEventSkipped( this, stage );
		return true;
	}

	/// <summary>Whether a command list or something that reacts to render stages may draw at <paramref name="stage"/>.</summary>
	bool MayDrawAt( Stage stage ) => HasCommandLists( stage ) || Scene.RenderThreadEventDrawsAt( this, stage );

	static readonly ProfileScope _executeCommandList = new( "Camera.ExecuteCommandList" );

	/// <summary>
	/// Custom command lists may read the normals G-buffer without declaring it. Keep it for those cameras.
	/// The built-in HUD and overlay commands don't read it.
	/// </summary>
	bool HasCustomCommandLists()
	{
		if ( _commandListsTaken )
		{
			foreach ( var list in takenCommandLists.Values )
			{
				foreach ( var entry in list )
				{
					if ( entry.List != _hudCommandList && entry.List != _overlayCommandList )
						return true;
				}
			}

			return false;
		}

		lock ( _commandListLock )
		{
			foreach ( var list in commandlists.Values )
			{
				foreach ( var entry in list )
				{
					if ( entry.List != _hudCommandList && entry.List != _overlayCommandList )
						return true;
				}
			}
		}

		return false;
	}

	/// <summary>
	/// Called during the render pipeline on a worker thread.
	/// </summary>
	private void ExecuteCommandLists( Stage stage, SceneCamera currentCamera )
	{
		Scene.RunRenderThreadEvent( this, stage );

		if ( _commandListsTaken )
		{
			// The frame's copy: written only while nothing draws, so read without the lock
			if ( !takenCommandLists.TryGetValue( stage, out var taken ) ) return;
			foreach ( var entry in taken )
				ExecuteCommandList( entry.List, entry.Flags, currentCamera );
			return;
		}

		// Never prepared for a frame (rendered by hand): the registrations as they are, copied so callbacks can change them
		CommandListEntry[] entries;
		int count;
		lock ( _commandListLock )
		{
			if ( !commandlists.TryGetValue( stage, out var list ) || list.Count == 0 )
				return;

			count = list.Count;
			entries = ArrayPool<CommandListEntry>.Shared.Rent( count );
			list.CopyTo( entries );
		}

		try
		{
			// The rented array can be larger than the captured registration count.
			for ( var i = 0; i < count; i++ )
				ExecuteCommandList( entries[i].List, entries[i].List.Flags, currentCamera );
		}
		finally
		{
			ArrayPool<CommandListEntry>.Shared.Return( entries, clearArray: true );
		}
	}

	static void ExecuteCommandList( CommandList list, CommandList.Flag flags, SceneCamera currentCamera )
	{
		using ( _executeCommandList.Start( list.DebugName ) )
		{
			// The view decides too: a reflection or other secondary view can turn post processing off.
			if ( flags.Contains( CommandList.Flag.PostProcess )
				&& (!currentCamera.EnablePostProcessing || (Graphics.IsActive && !Graphics.PostProcessEnabled)) )
				return;

			list.ExecuteOnRenderThread();
		}
	}
}
