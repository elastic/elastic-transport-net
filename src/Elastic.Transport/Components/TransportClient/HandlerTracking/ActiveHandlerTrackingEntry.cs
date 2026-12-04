// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information

#if !NETFRAMEWORK
using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;

namespace Elastic.Transport;

/// <summary>
/// Thread-safety: We treat this class as immutable except for the timer. Creating a new object
/// for the 'expiry' pool simplifies the threading requirements significantly.
/// <para>https://github.com/dotnet/runtime/blob/master/src/libraries/Microsoft.Extensions.Http/src/ActiveHandlerTrackingEntry.cs</para>
/// </summary>
internal sealed class ActiveHandlerTrackingEntry
{
	private static readonly TimerCallback TimerCallback = (s) => ((ActiveHandlerTrackingEntry)s!).Timer_Tick();
	private readonly object _lock;
	private bool _timerInitialized;
	private Timer? _timer;
	private TimerCallback? _callback;

	// When the handler recycles its own connections it is not rotated while it is in use; the timer then only lets an entry go that nothing has
	// asked for during the lifetime. Without it every key that is ever used, and a key can differ per request (a client certificate collection
	// made for the call, say), would stay in the cache, with its connection pool, for the life of the process.
	private readonly bool _expiresWhenIdle;

	/// <summary>True when the handler recycles its own connections: it is not rotated while in use, and goes when idle.</summary>
	public bool ExpiresWhenIdle => _expiresWhenIdle;
	private long _lastUsed = Stopwatch.GetTimestamp();

	public ActiveHandlerTrackingEntry(HandlerKey key, LifetimeTrackingHttpMessageHandler handler, TimeSpan lifetime, bool expiresWhenIdle = false)
	{
		Key = key;
		Handler = handler;
		Lifetime = lifetime;
		_expiresWhenIdle = expiresWhenIdle;

		_lock = new object();
	}

	public LifetimeTrackingHttpMessageHandler Handler { get; private set; }

	private sealed class ClientSlot(TimeSpan timeout, HttpClient client)
	{
		public TimeSpan Timeout { get; } = timeout;
		public HttpClient Client { get; } = client;
	}

	private ClientSlot? _client;

	/// <summary>
	/// The <see cref="HttpClient"/> over this entry's handler for <paramref name="timeout"/>. A client is a thin, thread-safe
	/// wrapper whose timeout is fixed, so the first timeout seen is cached with the entry and reused by every request; any
	/// other timeout gets a fresh client, as every request used to. The handler (the connection pool) is shared either way.
	/// </summary>
	public HttpClient GetClient(TimeSpan timeout)
	{
		if (_expiresWhenIdle)
			Volatile.Write(ref _lastUsed, Stopwatch.GetTimestamp());

		var slot = Volatile.Read(ref _client);
		if (slot is not null && slot.Timeout == timeout)
			return slot.Client;

		var client = new HttpClient(Handler, disposeHandler: false) { Timeout = timeout };
		if (slot is null)
			_ = Interlocked.CompareExchange(ref _client, new ClientSlot(timeout, client), null);

		return client;
	}

	public TimeSpan Lifetime { get; }

	public HandlerKey Key { get; }

	public void StartExpiryTimer(TimerCallback callback)
	{
		if (Lifetime == Timeout.InfiniteTimeSpan)
			return;

		if (Volatile.Read(ref _timerInitialized))
			return;

		StartExpiryTimerSlow(callback);
	}

	/// <summary>Stops the expiry timer for good: it is never armed again.</summary>
	public void StopExpiryTimer()
	{
		lock (_lock)
		{
			_timer?.Dispose();
			_timer = null;
			_timerInitialized = true;
		}
	}

	private void StartExpiryTimerSlow(TimerCallback callback)
	{
		Debug.Assert(Lifetime != Timeout.InfiniteTimeSpan);

		lock (_lock)
		{
			if (Volatile.Read(ref _timerInitialized))
				return;

			_callback = callback;
			_timer = NonCapturingTimer.Create(TimerCallback, this, Lifetime, Timeout.InfiniteTimeSpan);
			_timerInitialized = true;
		}
	}

	private void Timer_Tick()
	{
		Debug.Assert(_callback != null);
		Debug.Assert(_timer != null);

		lock (_lock)
		{
			if (_timer == null)
				return;

			if (_expiresWhenIdle)
			{
				var idle = TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - Volatile.Read(ref _lastUsed)) / (double)Stopwatch.Frequency);
				if (idle < Lifetime)
				{
					// used since it was last armed: look again when it could have been idle for the whole lifetime
					_ = _timer.Change(Lifetime - idle, Timeout.InfiniteTimeSpan);
					return;
				}
			}

			_timer.Dispose();
			_timer = null;

			_callback!(this);
		}
	}
}
#endif
