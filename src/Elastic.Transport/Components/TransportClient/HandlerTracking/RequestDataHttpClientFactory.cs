// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information

#if !NETFRAMEWORK
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Transport;

/// <summary>
/// Heavily modified version of DefaultHttpClientFactory, re-purposed for BoundConfiguration
/// <para>https://github.com/dotnet/runtime/blob/master/src/libraries/Microsoft.Extensions.Http/src/DefaultHttpClientFactory.cs</para>
/// </summary>
internal sealed class BoundConfigurationHttpClientFactory : IDisposable
{
	private readonly Func<BoundConfiguration, HttpMessageHandler> _createHttpClientHandler;
	private static readonly TimerCallback CleanupCallback = (s) => ((BoundConfigurationHttpClientFactory)s!).CleanupTimer_Tick();
	private readonly Func<HandlerKey, BoundConfiguration, Lazy<ActiveHandlerTrackingEntry>> _entryFactory;

	// Default time of 10s for cleanup seems reasonable.
	// Quick math:
	// 10 distinct named clients * expiry time >= 1s = approximate cleanup queue of 100 items
	//
	// This seems frequent enough. We also rely on GC occurring to actually trigger disposal.
	private readonly TimeSpan _defaultCleanupInterval = TimeSpan.FromSeconds(10);

	// We use a new timer for each regular cleanup cycle, protected with a lock. Note that this scheme
	// doesn't give us anything to dispose, as the timer is started/stopped as needed.
	//
	// There's no need for the factory itself to be disposable. If you stop using it, eventually everything will
	// get reclaimed.
	private Timer? _cleanupTimer;
	private readonly object _cleanupTimerLock;
	private readonly object _cleanupActiveLock;
	private int _disposed;

	// Collection of 'active' handlers.
	//
	// Using lazy for synchronization to ensure that only one instance of HttpMessageHandler is created
	// for each name.
	//
	private readonly ConcurrentDictionary<HandlerKey, Lazy<ActiveHandlerTrackingEntry>> _activeHandlers;

	/// <summary>
	/// The total number if in use message handlers, this number should not exceed the double digits
	/// for any default setup
	/// </summary>
	public int InUseHandlers => _activeHandlers.Count;

	private int _removedHandlers;
	/// <summary>
	/// The total amount of handlers that have been swapped over during the lifetime of the application.
	/// This can be high depending on how aggressive the DNS caching is setup.
	/// </summary>
	public int RemovedHandlers => _removedHandlers;

	// Collection of 'expired' but not yet disposed handlers.
	//
	// Used when we're rotating handlers so that we can dispose HttpMessageHandler instances once they
	// are eligible for garbage collection.
	//
	private readonly ConcurrentQueue<ExpiredHandlerTrackingEntry> _expiredHandlers;
	private readonly TimerCallback _expiryCallback;

	private readonly bool _handlerRecyclesItsConnections;
	private readonly TimeSpan _evictedDisposalDelay;

	/// <param name="createHttpClientHandler">Creates the handler of a connection pool.</param>
	/// <param name="handlerRecyclesItsConnections">
	/// True when the handler it creates replaces its own connections after <c>DnsRefreshTimeout</c> (<c>SocketsHttpHandler</c> does, through
	/// <c>PooledConnectionLifetime</c>, one connection at a time as each is next idle). The factory then keeps the handler: rotating it as well
	/// threw away the whole pool at once, so every request after a rotation waited for a new connection, and a TLS handshake, at the same moment.
	/// </param>
	/// <param name="evictedDisposalDelay">
	/// How long a handler that recycles its own connections is kept after it left the cache, before it is disposed: long enough for a request that
	/// took its client just before the entry expired to send. Requests already sent finish, whenever the handler is disposed (SocketsHttpHandler
	/// lets them). Defaults to 30 seconds.
	/// </param>
	public BoundConfigurationHttpClientFactory(
		Func<BoundConfiguration, HttpMessageHandler> createHttpClientHandler,
		bool handlerRecyclesItsConnections = false,
		TimeSpan? evictedDisposalDelay = null
	)
	{
		_createHttpClientHandler = createHttpClientHandler;
		_handlerRecyclesItsConnections = handlerRecyclesItsConnections;
		_evictedDisposalDelay = evictedDisposalDelay ?? TimeSpan.FromSeconds(30);
		// case-sensitive because named options is.
		_activeHandlers = new ConcurrentDictionary<HandlerKey, Lazy<ActiveHandlerTrackingEntry>>();
		_entryFactory = (key, boundConfiguration) =>
		{
			return new Lazy<ActiveHandlerTrackingEntry>(() => CreateHandlerEntry(key, boundConfiguration), LazyThreadSafetyMode.ExecutionAndPublication);
		};

		_expiredHandlers = new ConcurrentQueue<ExpiredHandlerTrackingEntry>();
		_expiryCallback = ExpiryTimer_Tick;

		_cleanupTimerLock = new object();
		_cleanupActiveLock = new object();
	}

	public HttpClient CreateClient(BoundConfiguration boundConfiguration)
	{
		Verify.NotNull(boundConfiguration);

#if NET8_0_OR_GREATER
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
#else
		if (Volatile.Read(ref _disposed) == 1)
			throw new ObjectDisposedException(nameof(BoundConfigurationHttpClientFactory));
#endif

		var key = new HandlerKey(boundConfiguration);

		// The client is cached on the handler entry, so it lives and rotates exactly as long as the handler it wraps.
		return GetEntry(key, boundConfiguration).GetClient(boundConfiguration.RequestTimeout);
	}

	private ActiveHandlerTrackingEntry GetEntry(HandlerKey key, BoundConfiguration boundConfiguration)
	{
		Verify.NotNull(boundConfiguration);

#if !NETSTANDARD2_0 && !NETFRAMEWORK
		var entry = _activeHandlers.GetOrAdd(key, _entryFactory, boundConfiguration).Value;
#else
		var entry = _activeHandlers.GetOrAdd(key, (k) => _entryFactory(k, boundConfiguration)).Value;
#endif

		StartHandlerEntryTimer(entry);

		return entry;
	}

	/// <summary>
	/// True when the handler replaces its own connections after a finite time, which rotating it would only repeat, at the cost of dropping the
	/// whole pool at once: a <c>SocketsHttpHandler</c> with a <c>PooledConnectionLifetime</c>, on its own or at the bottom of a chain of
	/// <see cref="DelegatingHandler"/>s (the default invoker, and a wrapping handler that wraps the default one). Anything else, a handler that
	/// replaces ours or one that is not a delegating handler, may not recycle its connections, so it is rotated as before.
	/// </summary>
	internal static bool RecyclesItsConnections(HttpMessageHandler handler)
	{
#if NET
		var innermost = handler;
		while (innermost is DelegatingHandler { InnerHandler: { } inner })
			innermost = inner;

		return innermost is SocketsHttpHandler sockets && sockets.PooledConnectionLifetime != Timeout.InfiniteTimeSpan;
#else
		return false;
#endif
	}

	private ActiveHandlerTrackingEntry CreateHandlerEntry(HandlerKey key, BoundConfiguration boundConfiguration)
	{
		// Wrap the handler so we can ensure the inner handler outlives the outer handler.
		var created = _createHttpClientHandler(boundConfiguration);
		var handler = new LifetimeTrackingHttpMessageHandler(created);

		// Note that we can't start the timer here. That would introduce a very very subtle race condition
		// with very short expiry times. We need to wait until we've actually handed out the handler once
		// to start the timer.
		//
		// Otherwise it would be possible that we start the timer here, immediately expire it (very short
		// timer) and then dispose it without ever creating a client. That would be bad. It's unlikely
		// this would happen, but we want to be sure.
		return new ActiveHandlerTrackingEntry(
			key,
			handler,
			boundConfiguration.DnsRefreshTimeout,
			expiresWhenIdle: _handlerRecyclesItsConnections || RecyclesItsConnections(created)
		);
	}

	private void ExpiryTimer_Tick(object? state)
	{
		// Dispose has taken the active handlers down already: there is nothing to rotate, and no cleanup timer to start.
		if (Volatile.Read(ref _disposed) == 1)
			return;

		var active = (ActiveHandlerTrackingEntry)state!;

		// The timer callback should be the only one removing from the active collection. If we can't find
		// our entry in the collection, then this is a bug.
		var removed = _activeHandlers.TryRemove(active.Key, out var found);
		if (removed)
			Interlocked.Increment(ref _removedHandlers);
		Debug.Assert(removed, "Entry not found. We should always be able to remove the entry");
		// ReSharper disable once RedundantNameQualifier
		Debug.Assert(found is not null && object.ReferenceEquals(active, found.Value), "Different entry found. The entry should not have been replaced");

		// A handler that recycles its own connections needs none of what follows: nobody has asked for it for the whole refresh interval, so it
		// is disposed after a short grace period, which closes its idle connections now instead of whenever the garbage collector gets to it.
		if (active.ExpiresWhenIdle)
		{
			if (active.Handler.InnerHandler is { } inner)
			{
				_ = Task.Delay(_evictedDisposalDelay).ContinueWith(
					static (_, handler) =>
					{
						try
						{
							((HttpMessageHandler)handler!).Dispose();
						}
						catch (Exception)
						{
							// ignored (ignored in HttpClientFactory too)
						}
					},
					inner,
					TaskScheduler.Default
				);
			}

			return;
		}

		// At this point the handler is no longer 'active' and will not be handed out to any new clients.
		// However we haven't dropped our strong reference to the handler, so we can't yet determine if
		// there are still any other outstanding references (we know there is at least one).
		//
		// We use a different state object to track expired handlers. This allows any other thread that acquired
		// the 'active' entry to use it without safety problems.
		var expired = new ExpiredHandlerTrackingEntry(active);
		_expiredHandlers.Enqueue(expired);

		StartCleanupTimer();
	}

	private void StartHandlerEntryTimer(ActiveHandlerTrackingEntry entry) => entry.StartExpiryTimer(_expiryCallback);

	private void StartCleanupTimer()
	{
		lock (_cleanupTimerLock)
			if (Volatile.Read(ref _disposed) == 0)
				_cleanupTimer ??= NonCapturingTimer.Create(CleanupCallback, this, _defaultCleanupInterval, Timeout.InfiniteTimeSpan);
	}

	private void StopCleanupTimer()
	{
		lock (_cleanupTimerLock)
		{
			_cleanupTimer?.Dispose();
			_cleanupTimer = null;
		}
	}

	private void CleanupTimer_Tick()
	{
		// Stop any pending timers, we'll restart the timer if there's anything left to process after cleanup.
		//
		// With the scheme we're using it's possible we could end up with some redundant cleanup operations.
		// This is expected and fine.
		//
		// An alternative would be to take a lock during the whole cleanup process. This isn't ideal because it
		// would result in threads executing ExpiryTimer_Tick as they would need to block on cleanup to figure out
		// whether we need to start the timer.
		StopCleanupTimer();

		if (!Monitor.TryEnter(_cleanupActiveLock))
		{
			// We don't want to run a concurrent cleanup cycle. This can happen if the cleanup cycle takes
			// a long time for some reason. Since we're running user code inside Dispose, it's definitely
			// possible.
			//
			// If we end up in that position, just make sure the timer gets started again. It should be cheap
			// to run a 'no-op' cleanup.
			StartCleanupTimer();
			return;
		}

		try
		{
			var initialCount = _expiredHandlers.Count;

			for (var i = 0; i < initialCount; i++)
			{
				// Since we're the only one removing from _expired, TryDequeue must always succeed.
				_expiredHandlers.TryDequeue(out var entry);
				Debug.Assert(entry != null, "Entry was null, we should always get an entry back from TryDequeue");
				if (entry is null)
					continue;

				if (entry.CanDispose)
				{
					try
					{
						entry.InnerHandler?.Dispose();
					}
					catch (Exception)
					{
						// ignored (ignored in HttpClientFactory too)
					}
				}
				// If the entry is still live, put it back in the queue so we can process it
				// during the next cleanup cycle.
				else
					_expiredHandlers.Enqueue(entry);
			}
		}
		finally
		{
			Monitor.Exit(_cleanupActiveLock);
		}

		// We didn't totally empty the cleanup queue, try again later.
		if (!_expiredHandlers.IsEmpty)
			StartCleanupTimer();
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) == 1)
			return;

		// The handlers still in use own connection pools and open sockets, and their timers would fire into a factory that is gone.
		foreach (var key in _activeHandlers.Keys)
		{
			if (!_activeHandlers.TryRemove(key, out var lazy) || !lazy.IsValueCreated)
				continue;

			var entry = lazy.Value;
			entry.StopExpiryTimer();
			try
			{
				entry.Handler.InnerHandler?.Dispose();
			}
			catch (Exception)
			{
				// ignored (ignored in HttpClientFactory too)
			}
		}

		//try to cleanup nicely
		CleanupTimer_Tick();
		StopCleanupTimer();

		//CleanupTimer might not cleanup everything because it will only dispose if the WeakReference allows it.
		// here we forcefully dispose a Client -> ConnectionSettings -> Connection -> BoundConfigurationHttpClientFactory
		var attempts = 0;
		do
		{
			attempts++;
			var initialCount = _expiredHandlers.Count;
			for (var i = 0; i < initialCount; i++)
			{
				// Since we're the only one removing from _expired, TryDequeue must always succeed.
				_expiredHandlers.TryDequeue(out var entry);
				try
				{
					entry!.InnerHandler?.Dispose();
				}
				catch (Exception)
				{
					// ignored (ignored in HttpClientFactory too)
				}
			}
		}
		while (attempts < 5 && !_expiredHandlers.IsEmpty);

	}
}
#endif
