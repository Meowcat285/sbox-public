namespace Borealis.Gpu;

/// <summary>
/// Thrown when a Vulkan call fails.
/// </summary>
public sealed class GpuException : Exception
{
	/// <summary>The VkResult the call returned, as a number.</summary>
	public int Result { get; }

	/// <summary>Whether it failed because the device is lost (<see cref="Device.IsLost"/>).</summary>
	public bool IsDeviceLost => Result == (int)Vulkan.VkResult.ErrorDeviceLost;

	internal GpuException( string call, Vulkan.VkResult result ) : base( $"{call} failed: {result}" )
	{
		Result = (int)result;
	}

	/// <summary>A failure that isn't a Vulkan result.</summary>
	public GpuException( string message ) : base( message )
	{
	}

	/// <summary>
	/// For a device that couldn't be made, how far it got: <c>loader</c> (no Vulkan 1.3 loader), <c>instance</c>,
	/// <c>adapter</c> (no GPU has what Borealis.Gpu needs), <c>device</c> (the chosen GPU's device couldn't be made); null
	/// for a failure once it was.
	/// </summary>
	public string Stage { get; internal set; }

	/// <summary>For a device that couldn't be made: each GPU it looked at and what that one lacked (null for the chosen one at <c>device</c>).</summary>
	public IReadOnlyList<GpuAdapterProblem> Adapters { get; internal set; } = [];
}

/// <summary>A GPU a device couldn't be made on, and what it lacked: features, limits or a Vulkan version, or the call that failed.</summary>
public sealed record GpuAdapterProblem( string Name, uint VendorId, uint DeviceId, string DriverVersion, string ApiVersion, string Missing );
