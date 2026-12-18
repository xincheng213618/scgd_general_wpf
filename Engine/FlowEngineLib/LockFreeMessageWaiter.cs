using System;
using System.Threading.Tasks;

namespace FlowEngineLib;

public class LockFreeMessageWaiter
{
	private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

	private readonly TimeSpan _defaultTimeout = TimeSpan.FromSeconds(60.0);

	public async Task<bool> WaitForMessageAsync(
		TimeSpan? timeout = null)
	{
		try
		{
			return await _tcs.Task
				.WaitAsync(timeout ?? _defaultTimeout)
				.ConfigureAwait(false);
		}
		catch (TimeoutException)
		{
			return false;
		}
	}

	public Task<bool> WaitForMessageAsync(int milliseconds = 6000)
	{
		return WaitForMessageAsync(TimeSpan.FromMilliseconds(milliseconds));
	}

	public void SignalMessageReceived()
	{
		_tcs.TrySetResult(result: true);
	}
}
