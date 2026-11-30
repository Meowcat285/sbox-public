using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// A material a device made for one owner alone (an engine material made or changed in code): given back
/// (<see cref="BackendDevice.ReleaseMaterial"/>) when the owner makes it again, or from the finalizer once the owner, the
/// only thing holding this, is collected. Only owned materials get one, so a shared material (a <c>.shader</c>'s, a file's)
/// is never finalized, and one borrowed from another owner stays that owner's to give back.
/// </summary>
internal sealed class OwnedMaterial
{
	BackendDevice device;

	public OwnedMaterial( BackendDevice device, GpuMaterial material )
	{
		this.device = device;
		Material = material;
		if ( device is null || material is null ) GC.SuppressFinalize( this );
	}

	public GpuMaterial Material { get; }

	/// <summary>Give it back now (its owner made it again); once, and not again from the finalizer.</summary>
	public void Release()
	{
		if ( Interlocked.Exchange( ref device, null ) is not { } owner ) return;
		GC.SuppressFinalize( this );
		owner.ReleaseMaterial( Material );
	}

	~OwnedMaterial() => device?.ReleaseMaterial( Material );
}
