using System.Text.Json.Nodes;
using static Sandbox.SceneCubemap;

namespace Sandbox;

public partial class EnvmapProbe
{
	public override int ComponentVersion => 2;

	/// <summary>
	/// v1
	/// - Changed RenderDynamically bool to Mode enum.
	/// </summary>
	[Expose, JsonUpgrader( typeof( EnvmapProbe ), 1 )]
	static void Upgrader_v1( JsonObject obj )
	{
		if ( obj.TryGetPropertyValue( "RenderDynamically", out var renderDynamically ) )
		{
			var isDynamic = (bool)renderDynamically;
			obj["Mode"] = isDynamic ? "Realtime" : "CustomTexture";
		}
	}

	/// <summary>
	/// v2
	/// - Projection is drawn as it says. Before, every probe was box-projected whatever it said, so a saved Sphere probe (the
	///   default) becomes Box and looks as it did.
	/// </summary>
	[Expose, JsonUpgrader( typeof( EnvmapProbe ), 2 )]
	internal static void Upgrader_v2( JsonObject obj )
	{
		var sphere = !obj.TryGetPropertyValue( "Projection", out var projection ) || projection is null
			|| projection.GetValueKind() switch
			{
				System.Text.Json.JsonValueKind.String => (string)projection == nameof( ProjectionMode.Sphere ),
				System.Text.Json.JsonValueKind.Number => (int)projection == (int)ProjectionMode.Sphere,
				_ => false,
			};

		if ( sphere ) obj["Projection"] = nameof( ProjectionMode.Box );
	}
}
