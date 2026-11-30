namespace Borealis;

/// <summary>
/// A material: a shader and its values, which the device turns into pipeline state for a shader mode. Equal materials are
/// the same object, so identity works as a sort and batching key.
/// </summary>
public abstract class GpuMaterial : IDisposable
{
	/// <summary>
	/// Its name or asset path, for diagnostics.
	/// </summary>
	public abstract string Name { get; }

	/// <summary>
	/// Why it doesn't draw as its file says (not built, a shader that won't load, a file that can't be read), or null when it
	/// does. A fallback drawn in place of a shared material (the depth-only material) would draw the wrong thing everywhere.
	/// </summary>
	internal string FellBack { get; set; }

	/// <summary>
	/// Whether it blends (its <c>translucent</c> attribute).
	/// </summary>
	public abstract bool IsTranslucent { get; }

	/// <summary>
	/// Whether it alpha tests (its <c>alphatest</c> attribute).
	/// </summary>
	public abstract bool IsAlphaTest { get; }

	/// <summary>
	/// Whether its GPU-driven draws dither a LOD cross-fade (resident instanced meshes, <c>sbox/lod_fade.slangh</c>): every
	/// pass of such a draw has a pixel stage that clips. Draws of other materials switch LODs at once.
	/// </summary>
	public virtual bool DithersLodFade => false;

	/// <summary>
	/// Whether it samples a copy of the frame (its <c>bWantsFBCopyTexture</c> attribute).
	/// </summary>
	public abstract bool ReadsFrameBuffer { get; }

	/// <summary>
	/// Whether its depth can draw with the shared depth-only material (its <c>ShadowFastPath</c> attribute).
	/// </summary>
	public abstract bool ShadowFastPath { get; }

	/// <summary>
	/// Whether it draws both faces (its <c>F_RENDER_BACKFACES</c>, which its shader needn't declare): its back faces lit from
	/// their own side, in every pass, shadows too, whatever its shader's render state culls.
	/// </summary>
	public virtual bool DrawsTwoSided => false;

	/// <summary>
	/// Whether its depth draws take the shared depth-only material now, whatever their draws' own fast-path flags: a material
	/// whose shader, once compiled, is known to place vertices from their positions alone, and that draws opaque, one-sided,
	/// without alpha test or depth bias of its own. Read as draw lists are built.
	/// </summary>
	public virtual bool DepthOnlyNow => false;

	static int depthOnlyEpoch;

	/// <summary>
	/// Moves on whenever any material's <see cref="DepthOnlyNow"/> may have changed, so what's made from every material's
	/// answer is only made again then.
	/// </summary>
	internal static int DepthOnlyEpoch => System.Threading.Volatile.Read( ref depthOnlyEpoch );

	/// <summary>Called when something <see cref="DepthOnlyNow"/> reads changes: a material's render state or program.</summary>
	internal static void DepthOnlyMayHaveChanged() => System.Threading.Interlocked.Increment( ref depthOnlyEpoch );

	static int changeStamps;
	int changed;

	/// <summary>
	/// The <see cref="ChangeStamp"/> at which what decides how its draws are classified (<see cref="IsTranslucent"/>,
	/// <see cref="IsAlphaTest"/>, <see cref="ShadowFastPath"/>, <see cref="ReadsFrameBuffer"/>, <see cref="NeedsStencil"/>)
	/// last changed: 0 if it never has. A mesh made from its flags at an earlier stamp is out of date
	/// (<see cref="RenderMesh.MaterialsChanged"/>).
	/// </summary>
	internal int ChangedAt => System.Threading.Volatile.Read( ref changed );

	/// <summary>
	/// One counter every material's <see cref="ChangedAt"/> is taken from, so it only moves on: what was made at a stamp is
	/// out of date once any of its materials has a later one.
	/// </summary>
	internal static int ChangeStamp => System.Threading.Volatile.Read( ref changeStamps );

	/// <summary>Called when what its draws are classified by may have changed (a reload, features set in code).</summary>
	internal void Restamp() => System.Threading.Volatile.Write( ref changed, System.Threading.Interlocked.Increment( ref changeStamps ) );

	/// <summary>
	/// Set once a device let it go (released by its owner, or freed): a draw kept from before that still draws it notes it
	/// (<see cref="Drawn"/>), so what it makes again for it (GPU-driven records, material objects) is kept while such draws
	/// last and retired once they stop.
	/// </summary>
	internal volatile bool LetGo;
	volatile bool drawnSinceTaken;

	/// <summary>A draw uses it: noted when it was let go (<see cref="LetGo"/>), nothing otherwise.</summary>
	internal void Drawn()
	{
		if ( LetGo ) drawnSinceTaken = true;
	}

	/// <summary>Whether a draw used it since this was last asked (<see cref="Drawn"/>), and start again.</summary>
	internal bool TakeDrawn()
	{
		var drawn = drawnSinceTaken;
		drawnSinceTaken = false;
		return drawn;
	}

	/// <summary>
	/// Whether <see cref="DepthOnlyNow"/> may still change by itself (a surface whose program is still compiling): what is
	/// made once from it is made again until it settles.
	/// </summary>
	public virtual bool DepthOnlyPending => false;

	/// <summary>
	/// Whether its vertex stage places vertices itself from what they hold rather than from their positions (a water
	/// surface's clipmap cells): levels simplified from its meshes' positions (<see cref="GpuMesh"/>'s generated levels)
	/// don't keep its shape. Null while that isn't known yet (a surface still compiling).
	/// </summary>
	public virtual bool? PlacesVertices => false;

	/// <summary>
	/// Whether it's known to draw nothing in depth-only passes (shadow maps, the depth prepass), so their draws of it are left
	/// out rather than tried: a translucent surface that casts no shadow of its own (no translucent depth pass, once its
	/// program has compiled) and has no <c>.shader</c> to draw it instead. Read as draws are recorded.
	/// </summary>
	public virtual bool DrawsNoDepth => false;

	/// <summary>
	/// Whether its vertex stage moves vertices over time (wind in foliage), as the shader declares with
	/// <c>BoolAttribute( AnimatesVertices, true )</c>: a static object drawn with it at any LOD isn't a static caster, as a light's
	/// static shadow cache can't hold its motion, so lights draw it live. The sun's far cascade cache, which picks LODs by their
	/// own texels, holds the LODs of it that don't animate. Null while that isn't known yet (a surface still compiling).
	/// </summary>
	public virtual bool? AnimatesVertices => false;

	/// <summary>
	/// Whether its shader reads the sun's shadow maps away from the surfaces a view's depth holds (a post-process or compute
	/// effect that ray-marches light shafts or fog), as it declares with <c>BoolAttribute( ReadsSunShadowsOffSurfaces, true )</c>.
	/// A dispatch or full-screen draw of it tells the device (<see cref="GpuDevice.NoteUse"/>), and for a few frames after the sun
	/// shadow views' receiver masks keep every caster (<see cref="Shadows.ShadowReceiverMasks.EffectsReadSunShadows"/>), as they
	/// do for the built-in volumetric fog.
	/// </summary>
	internal virtual bool ReadsSunShadowsOffSurfaces => false;

	/// <summary>
	/// Whether it's lit from a light probe when its object isn't lightmapped.
	/// </summary>
	public abstract bool NeedsLightProbe { get; }

	/// <summary>
	/// Whether it needs a light probe (<see cref="NeedsLightProbe"/>) that the engine's flags for its objects don't ask for:
	/// the engine reads the attribute from the compiled material and the shader it names, and a shader alias's older compiled
	/// file (<c>complex.shader_c</c>) doesn't export the attribute that the shader it's drawn as declares.
	/// </summary>
	internal virtual bool NeedsUnflaggedLightProbe => false;

	/// <summary>
	/// Whether its draws need a stencil to be right (they write one, or test it against something other than zero), so a
	/// view drawing it gets a depth target with stencil (<see cref="RenderSystem.DepthFormat"/>). False where the device
	/// can't tell; such a device keeps stencil on every view (<see cref="GpuDevice.KnowsStencilUse"/>).
	/// </summary>
	public virtual bool NeedsStencil => false;

	/// <summary>
	/// Materials with equal keys share a shader and most of their state, so switching between them is cheap.
	/// </summary>
	public abstract ulong SimilarityKey { get; }

	/// <summary>
	/// Release it. Only for materials this renderer created.
	/// </summary>
	public abstract void Dispose();

	/// <inheritdoc/>
	public override string ToString() => Name;
}
