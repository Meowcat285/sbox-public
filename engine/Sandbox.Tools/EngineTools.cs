namespace Editor
{

	internal static class EngineTools
	{
		public record ToolDescription( string Name, string Description, string Library, string Icon );

		/// <summary>
		/// All native tools registered on this machine, including unavailable tools.
		/// </summary>
		internal static IReadOnlyList<ToolDescription> All { get; } = new List<ToolDescription>
		{
			new ToolDescription( "Hammer",                  "For editing maps",                 "hammer",               "handyman" ),
			new ToolDescription( "Material Editor",         "For editing materials",            "met",                  "insert_photo" ),
			new ToolDescription( "Model Editor",            "For editing models",               "modeldoc_editor",      "view_in_ar" ),
		}.AsReadOnly();

		internal const string HammerLibrary = "hammer";

		/// <summary>
		/// Hammer is being retired in favour of the scene editor. It stays loaded, but the editor's menus leave it out
		/// unless the editor starts with <c>-hammer</c>, or the <c>editor_hammer</c> ConVar is set.
		/// </summary>
		[ConVar( "editor_hammer", Help = "Show Hammer in the editor's menus and open .vmap files in it. Hammer is being retired: convert maps to scenes instead." )]
		internal static bool ShowHammer { get; set; } = Sandbox.Utility.CommandLine.HasSwitch( "-hammer" );

		/// <summary>
		/// The native tools the editor's menus list: all of them, less Hammer while it's hidden.
		/// </summary>
		internal static IEnumerable<ToolDescription> Listed => All.Where( x => IsListed( x.Library ) );

		internal static bool IsListed( string library )
		{
			return ShowHammer || !string.Equals( library, HammerLibrary, System.StringComparison.OrdinalIgnoreCase );
		}

		/// <summary>
		/// Says why a .vmap didn't open, while Hammer is hidden, and what to do instead.
		/// </summary>
		internal static void ShowHammerHidden( string mapPath )
		{
			EditorUtility.DisplayDialog(
				"Hammer Is Hidden",
				$"Hammer is being retired. To edit {System.IO.Path.GetFileName( mapPath ?? "this map" )} in the scene editor, right-click it in the asset browser and choose Convert to Scene. " +
				"To use Hammer for now, start the editor with -hammer.",
				icon: "🔨" );
		}

		static readonly HashSet<string> UnavailableTools = new( System.StringComparer.OrdinalIgnoreCase );

		internal static void SetAvailable( string library )
		{
			UnavailableTools.Remove( library );
		}

		internal static void SetUnavailable( string library )
		{
			UnavailableTools.Add( library );
		}

		internal static bool IsAvailable( string library )
		{
			return !UnavailableTools.Contains( library );
		}

		internal static bool EnsureAvailable( string library )
		{
			if ( !UnavailableTools.Contains( library ) )
			{
				return true;
			}

			var tool = All.FirstOrDefault( x => x.Library.Equals( library, System.StringComparison.OrdinalIgnoreCase ) );
			EditorUtility.DisplayDialog(
				$"{tool?.Name ?? "Editor"} Unavailable",
				GetUnavailableMessage() );
			return false;
		}

		internal static string GetUnavailableMessage()
		{
			if ( !System.OperatingSystem.IsWindows() )
			{
				return "Native tools aren't supported on non-Windows builds.";
			}

			return "The native editor library couldn't be loaded.";
		}

		internal static void ShowTool( ToolDescription tool )
		{
			if ( !EnsureAvailable( tool.Library ) )
			{
				return;
			}

			Native.ToolGlue.ShowTool( $"tools/{tool.Library}.dll" );
		}
	}
}
