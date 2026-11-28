using System;

namespace Editor.VmapImport;

static partial class MapSceneImporter
{
	/// <summary>
	/// How an imported map is lit, and why: <see cref="SceneLightingMode.Lightmap"/> (the C# lightmap baker,
	/// <see cref="BakedLightmap"/>) or <see cref="SceneLightingMode.IBL"/>, where lights stay realtime and DDGI
	/// (<see cref="IndirectLightVolume"/>) gives the bounce.
	/// </summary>
	/// <param name="Mode">The lighting mode the scene gets.</param>
	/// <param name="Reason">Why, in a sentence.</param>
	/// <param name="BakedLights">Lights that asked for baked direct light (Hammer's Baked or Stationary).</param>
	/// <param name="DynamicLights">Lights that asked to be realtime only.</param>
	/// <param name="LuxelSize">Roughly how big a luxel gets with the scene's meshes in one lightmap, in units.</param>
	internal readonly record struct LightingChoice( SceneLightingMode Mode, string Reason, int BakedLights, int DynamicLights, float LuxelSize );

	/// <summary>
	/// The coarsest luxel a lightmap bake is chosen for, in units. Coarser than this, baked shadows of door frames and
	/// window bars smear away; DDGI with realtime shadow maps keeps them.
	/// </summary>
	internal const float CoarsestLuxel = 16;

	// The share of a lightmap its charts fill once packed, with their padding
	const float LightmapFill = 0.5f;

	/// <summary>
	/// Choose how an imported scene is lit from what its lights ask for. Hammer's Baked and Stationary lights want baked
	/// direct light and baked shadows, which only the lightmap baker gives, so any of them choose
	/// <see cref="SceneLightingMode.Lightmap"/>, unless there's nothing to lightmap or the scene's meshes are too big for
	/// one lightmap at <see cref="CoarsestLuxel"/>. With only realtime lights there's no direct light to bake: the scene stays
	/// <see cref="SceneLightingMode.IBL"/>, its lights as they are and DDGI for the bounce.
	/// </summary>
	internal static LightingChoice ChooseLighting( Scene scene )
	{
		int baked = 0, dynamic = 0;
		foreach ( var light in scene.Components.GetAll<Light>( FindMode.EverythingInSelfAndDescendants ) )
		{
			if ( !light.Enabled ) continue;
			if ( light.GameObject.IsStatic ) baked++;
			else dynamic++;
		}

		var size = (int)BakedLightmap.LightmapSize.Size4096;
		var area = 0.0;
		foreach ( var mesh in scene.Components.GetAll<MeshComponent>( FindMode.EverythingInSelfAndDescendants ) )
			if ( mesh.Mesh is not null && !mesh.HideInGame ) area += SurfaceArea( mesh.Mesh, mesh.WorldTransform );
		var luxel = (float)Math.Sqrt( area / (LightmapFill * size * size) );
		var models = scene.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelfAndDescendants ).Count( x => x.GameObject.IsStatic );

		if ( baked == 0 )
			return new( SceneLightingMode.IBL, dynamic == 0
				? "The map has no lights to bake. It stays IBL: sky and probes light it, and DDGI gives the bounce."
				: $"Its {dynamic} lights are all dynamic, so there's no direct light to bake. They stay realtime and DDGI gives the bounce.", baked, dynamic, luxel );

		if ( area == 0 && models == 0 )
			return new( SceneLightingMode.IBL, $"{baked} lights ask to be baked, but the map has no meshes or static props to lightmap. It stays IBL.", baked, dynamic, luxel );

		if ( luxel > CoarsestLuxel )
			return new( SceneLightingMode.IBL, $"{baked} lights ask to be baked, but one {size}x{size} lightmap over the map's meshes gives {luxel:0} unit luxels, too coarse for baked shadows. " +
				"They stay realtime with shadow maps and DDGI gives the bounce.", baked, dynamic, luxel );

		return new( SceneLightingMode.Lightmap, $"{baked} of its {baked + dynamic} lights ask for baked direct light and shadows, which the lightmap baker gives " +
			$"(about {MathF.Max( luxel, 0.25f ):0.#} unit luxels). Dynamic ones stay realtime.", baked, dynamic, luxel );
	}

	/// <summary>
	/// Light the scene as chosen. A lightmap is set up as Hammer bakes: a baked sun casts no realtime shadows and a
	/// stationary one only those of what moves, so the bake doesn't turn the suns' realtime static shadows on. Its
	/// indirect light comes from the lightmap and the probes the bake fills, which DDGI would replace where it reaches, so
	/// the indirect light volumes made from Hammer's probe volumes are turned off. Nothing is baked here.
	/// </summary>
	internal static void ApplyLighting( Scene scene, LightingChoice choice )
	{
		scene.LightingMode = choice.Mode;
		if ( scene.Lightmap is not { } lightmap ) return;

		lightmap.RealtimeSunShadows = false;
		foreach ( var volume in scene.Components.GetAll<IndirectLightVolume>( FindMode.EverythingInSelfAndDescendants ) )
			volume.Enabled = false;
	}

	static double SurfaceArea( PolygonMesh mesh, Transform transform )
	{
		var area = 0.0;
		foreach ( var face in mesh.FaceHandles )
		{
			Vector3 first = default, previous = default;
			var corner = 0;
			foreach ( var position in mesh.GetFaceVertexPositions( face, transform ) )
			{
				if ( corner == 0 ) first = position;
				else if ( corner > 1 ) area += Vector3.Cross( previous - first, position - first ).Length * 0.5;
				previous = position;
				corner++;
			}
		}
		return area;
	}
}
