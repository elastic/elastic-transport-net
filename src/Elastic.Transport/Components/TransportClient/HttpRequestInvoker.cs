// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#if !NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Transport.Diagnostics;
using Elastic.Transport.Extensions;
using static System.Net.DecompressionMethods;

namespace Elastic.Transport;

/// <summary>
/// The default <see cref="IRequestInvoker"/> implementation. Uses <see cref="HttpClient" /> to make requests.
/// </summary>
public class HttpRequestInvoker : IRequestInvoker
{
	private static readonly string MissingConnectionLimitMethodError = $"Your target platform does not support {nameof(TransportConfigurationDescriptor.ConnectionLimit)}" +
		$" please set {nameof(TransportConfigurationDescriptor.ConnectionLimit)} to -1 on your configuration." +
		$" this will cause the {nameof(HttpClientHandler.MaxConnectionsPerServer)} not to be set on {nameof(HttpClientHandler)}";

	private string? _expectedCertificateFingerprint;

	/// <summary>
	/// Create a new instance of the <see cref="HttpRequestInvoker"/>.
	/// </summary>
	public HttpRequestInvoker() : this(new DefaultResponseFactory())
	{ }

	internal HttpRequestInvoker(ResponseFactory responseFactory)
	{
		ResponseFactory = responseFactory;
		// on .NET the handler is the SocketsHttpHandler made here, and the factory sees that it recycles its own connections (PooledConnectionLifetime)
		HttpClientFactory = new BoundConfigurationHttpClientFactory(CreateHttpClientHandler);
	}

	/// <summary>
	/// Allows consumers to inject their own HttpMessageHandler, and optionally call our default implementation.
	/// </summary>
	public HttpRequestInvoker(Func<HttpMessageHandler, BoundConfiguration, HttpMessageHandler> wrappingHandler) : this(
			wrappingHandler,
			new DefaultResponseFactory()
		)
	{ }

	internal HttpRequestInvoker(Func<HttpMessageHandler, BoundConfiguration, HttpMessageHandler> wrappingHandler, ResponseFactory responseFactory)
	{
		ResponseFactory = responseFactory;
		HttpClientFactory = new BoundConfigurationHttpClientFactory(r =>
		{
			var defaultHandler = CreateHttpClientHandler(r);
			return wrappingHandler(defaultHandler, r);
		});
	}

	/// <summary>
	/// Replaces the handler the invoker makes. <paramref name="createHandler"/> is called once for each distinct set of connection settings (the same key
	/// that decides when a handler is shared), and the handler it returns is cached, rotated every <see cref="ITransportConfiguration.DnsRefreshTimeout"/> and
	/// disposed by the invoker. Use it when the handler comes from somewhere else, from an <c>IHttpMessageHandlerFactory</c> for one, and the handler this
	/// invoker would build is not wanted: the settings that configure that handler (proxy, certificates, compression, connection limit) are then the business
	/// of <paramref name="createHandler"/>.
	/// </summary>
	/// <param name="createHandler">Makes the handler for a bound configuration.</param>
	public HttpRequestInvoker(Func<BoundConfiguration, HttpMessageHandler> createHandler) : this(createHandler, new DefaultResponseFactory())
	{ }

	internal HttpRequestInvoker(Func<BoundConfiguration, HttpMessageHandler> createHandler, ResponseFactory responseFactory)
	{
		Verify.NotNull(createHandler);
		ResponseFactory = responseFactory;
		HttpClientFactory = new BoundConfigurationHttpClientFactory(createHandler);
	}

	/// <inheritdoc />
	public ResponseFactory ResponseFactory { get; }

	/// <inheritdoc cref="BoundConfigurationHttpClientFactory.InUseHandlers" />
	public int InUseHandlers => HttpClientFactory.InUseHandlers;

	/// <inheritdoc cref="BoundConfigurationHttpClientFactory.RemovedHandlers" />
	public int RemovedHandlers => HttpClientFactory.RemovedHandlers;

	private static DiagnosticSource DiagnosticSource { get; } = new DiagnosticListener(DiagnosticSources.HttpConnection.SourceName);

	private BoundConfigurationHttpClientFactory HttpClientFactory { get; }

	/// <inheritdoc cref="IRequestInvoker.Request{TResponse}" />
	public TResponse Request<TResponse>(
		Endpoint endpoint,
		BoundConfiguration boundConfiguration,
		PostData? postData
	) where TResponse : TransportResponse, new() => RequestCoreAsync<TResponse>(false, endpoint, boundConfiguration, postData).EnsureCompleted();

	/// <inheritdoc cref="IRequestInvoker.RequestAsync{TResponse}" />
	public Task<TResponse> RequestAsync<TResponse>(
		Endpoint endpoint,
		BoundConfiguration boundConfiguration,
		PostData? postData,
		CancellationToken cancellationToken
	) where TResponse : TransportResponse, new() => RequestCoreAsync<TResponse>(true, endpoint, boundConfiguration, postData, cancellationToken).AsTask();

	// a timer cannot be set further out than this
	private static readonly TimeSpan MaximumTimer = TimeSpan.FromDays(40);

	private async ValueTask<TResponse> RequestCoreAsync<TResponse>(
		bool isAsync,
		Endpoint endpoint,
		BoundConfiguration boundConfiguration,
		PostData? postData,
		CancellationToken cancellationToken = default
	) where TResponse : TransportResponse, new()
	{
		var client = GetClient(boundConfiguration);
		HttpResponseMessage? responseMessage;
		int? statusCode = null;
		Stream? responseStream = null;
		Exception? ex = null;
		string? contentType = null;
		long contentLength = -1;
		IDisposable? receivedResponse = DiagnosticSources.SingletonDisposable;
		ReadOnlyDictionary<TcpState, int>? tcpStats = null;
		ReadOnlyDictionary<string, ThreadPoolStatistics>? threadPoolStats = null;
		Dictionary<string, IEnumerable<string>>? responseHeaders = null;

		var beforeTicks = Stopwatch.GetTimestamp();

		// What the body is read with: the caller's token, and once the headers are in, the time that is left of the request's timeout
		var readToken = cancellationToken;
		CancellationTokenSource? bodyTimeout = null;

		try
		{
			var requestMessage = CreateHttpRequestMessage(endpoint, boundConfiguration, isAsync);

			if (postData is not null)
			{
				if (isAsync)
					await SetContentAsync(requestMessage, boundConfiguration, postData, cancellationToken).ConfigureAwait(false);
				else
					SetContent(requestMessage, boundConfiguration, postData);

				ApplyContentHeaders(requestMessage, boundConfiguration);
			}

			using (requestMessage.Content ?? (IDisposable)Stream.Null)
			{
				if (boundConfiguration.EnableTcpStats)
					tcpStats = TcpStats.GetStates();

				if (boundConfiguration.EnableThreadPoolStats)
					threadPoolStats = ThreadPoolStats.GetStats();

				var prepareRequestMs = (Stopwatch.GetTimestamp() - beforeTicks) / (Stopwatch.Frequency / 1000);

				if (
					prepareRequestMs > OpenTelemetry.MinimumMillisecondsToEmitTimingSpanAttribute && OpenTelemetry.CurrentSpanIsElasticTransportOwnedHasListenersAndAllDataRequested
				)
					Activity.Current?.SetTag(OpenTelemetryAttributes.ElasticTransportPrepareRequestMs, prepareRequestMs);

				if (isAsync)
				{
					responseMessage = await client.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
				}
				else
#if NET
					responseMessage = client.Send(requestMessage, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
#else
					responseMessage = client.SendAsync(requestMessage!, HttpCompletionOption.ResponseHeadersRead, cancellationToken).GetAwaiter().GetResult();
#endif

				receivedResponse = responseMessage;
				statusCode = (int)responseMessage.StatusCode;
			}

			contentType = responseMessage.Content.Headers.ContentType?.ToString();
			responseHeaders = ParseHeaders(boundConfiguration, responseMessage);

			if (responseMessage.Content != null)
			{
				if (isAsync)
#if NET
					responseStream = await responseMessage.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
#else
					responseStream = await responseMessage.Content.ReadAsStreamAsync().ConfigureAwait(false);
#endif
				else
#if NET
					responseStream = responseMessage.Content.ReadAsStream(cancellationToken);
#else
					responseStream = responseMessage.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
#endif
			}

			// We often won't have the content length as most responses are GZip compressed and the HttpContent ditches this when AutomaticDecompression is enabled.
			contentLength = responseMessage!.Content!.Headers.ContentLength ?? -1;

			// The HttpClient's timeout (the request timeout) ends with the headers: the body is read after, and a node that sends the headers
			// and then stalls (a half-open connection, a node that is paused) would keep the call waiting for ever, with no failure to fail
			// over from. The body gets what is left of the request timeout. A synchronous read has no token to cancel.
			if (isAsync && responseStream is not null && boundConfiguration.RequestTimeout != Timeout.InfiniteTimeSpan)
			{
				var spent = TimeSpan.FromTicks((Stopwatch.GetTimestamp() - beforeTicks) * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
				var left = boundConfiguration.RequestTimeout - spent;
				if (left < MaximumTimer)
				{
					bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
					bodyTimeout.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
					readToken = bodyTimeout.Token;
				}
			}
		}
		catch (TaskCanceledException e)
		{
			ex = e;
		}
		catch (HttpRequestException e)
		{
			ex = e;
		}

		TResponse response;

		try
		{
			try
			{
				response = await CreateResponseAsync().ConfigureAwait(false);
			}
			// The headers arrived and then the body could not be read: the connection was reset, closed early or cancelled. That is a
			// failed request like one that fails before the headers (the catches above), and not an exception out of the invoker
			// that no node is told about: the transport fails over to the next node and, with ThrowExceptions off, returns the failure.
			catch (Exception e) when (responseStream is not null && e is IOException or HttpRequestException or OperationCanceledException)
			{
				responseStream.Dispose();
				receivedResponse?.Dispose();
				responseStream = null;
				receivedResponse = null;
				ex = e;
				statusCode = null;
				responseHeaders = null;
				response = await CreateResponseAsync().ConfigureAwait(false);
			}

			// Unless indicated otherwise by the TransportResponse, we've now handled the response stream, so we can dispose of the HttpResponseMessage
			// to release the connection. In cases, where the derived response works directly on the stream, it can be left open and additional IDisposable
			// resources can be linked such that their disposal is deferred.
			if (response.LeaveOpen)
				response.LinkedDisposables = [receivedResponse!, responseStream!];
			else
			{
				responseStream?.Dispose();
				receivedResponse?.Dispose();
			}

			RequestInvokerHelpers.SetOtelAttributes(boundConfiguration, response);
			return response;
		}
		catch
		{
			// if there's an exception, ensure we always release the stream and response so that the connection is freed.
			responseStream?.Dispose();
			receivedResponse?.Dispose();
			throw;
		}
		finally
		{
			bodyTimeout?.Dispose();
		}

		// what the response is made of when it is made: the exception, status, headers and stream are read when called, and change if
		// the body could not be read
		ValueTask<TResponse> CreateResponseAsync() =>
			isAsync
				? ResponseFactory.CreateAsync<TResponse>(
					endpoint,
					boundConfiguration,
					postData,
					ex,
					statusCode,
					responseHeaders,
					responseStream!,
					contentType,
					contentLength,
					threadPoolStats,
					tcpStats,
					readToken
				)
				: new ValueTask<TResponse>(
					ResponseFactory.Create<TResponse>(
						endpoint,
						boundConfiguration,
						postData,
						ex,
						statusCode,
						responseHeaders,
						responseStream!,
						contentType,
						contentLength,
						threadPoolStats,
						tcpStats
					)
				);
	}

	private static Dictionary<string, IEnumerable<string>>? ParseHeaders(BoundConfiguration boundConfiguration, HttpResponseMessage responseMessage)
	{
		Dictionary<string, IEnumerable<string>>? responseHeaders = null;
		var defaultHeadersForProduct = boundConfiguration.ConnectionSettings.ProductRegistration.DefaultHeadersToParse();
		foreach (var headerToParse in defaultHeadersForProduct)
		{
			if (responseMessage.Headers.TryGetValues(headerToParse, out var values))
			{
				responseHeaders ??= [];
				responseHeaders.Add(headerToParse, values);
			}
		}

		// Indexer assignment rather than Add: the product's default telemetry headers may also be requested
		// via ParseAllHeaders or ResponseHeadersToParse, and Add would throw on the duplicate key.
		if (boundConfiguration.ParseAllHeaders)
		{
			foreach (var header in responseMessage.Headers)
			{
				responseHeaders ??= [];
				responseHeaders[header.Key] = header.Value;
			}
		}
		else if (boundConfiguration.ResponseHeadersToParse is { Count: > 0 })
		{
			foreach (var headerToParse in boundConfiguration.ResponseHeadersToParse)
			{
				if (responseMessage.Headers.TryGetValues(headerToParse, out var values))
				{
					responseHeaders ??= [];
					responseHeaders[headerToParse] = values;
				}
			}
		}

		return responseHeaders;
	}

	private HttpClient GetClient(BoundConfiguration boundConfiguration) => HttpClientFactory.CreateClient(boundConfiguration);

	/// <summary>
	/// Creates an instance of <see cref="HttpMessageHandler" /> using the <paramref name="boundConfiguration" />.
	/// This method is virtual so subclasses of <see cref="HttpRequestInvoker" /> can modify the instance if needed.
	/// </summary>
	/// <param name="boundConfiguration">An instance of <see cref="BoundConfiguration" /> describing where and how to call out to</param>
	/// <exception cref="Exception">
	/// Can throw if <see cref="ITransportConfiguration.ConnectionLimit" /> is set but the platform does
	/// not allow this to be set on <see cref="HttpClientHandler.MaxConnectionsPerServer" />
	/// </exception>
	protected HttpMessageHandler CreateHttpClientHandler(BoundConfiguration boundConfiguration)
	{
#if NET
		return CreateSocketsHttpHandler(boundConfiguration);
#else
		return CreateLegacyHttpClientHandler(boundConfiguration);
#endif
	}

#if NET
	private HttpMessageHandler CreateSocketsHttpHandler(BoundConfiguration boundConfiguration)
	{
		var handler = new System.Net.Http.SocketsHttpHandler
		{
			AutomaticDecompression = boundConfiguration.HttpCompression ? GZip | Deflate : None,
			// Proactively recycle connections so that DNS changes are picked up and
			// cloud load-balancer idle-timeout closures don't produce stale pooled connections.
			PooledConnectionLifetime = boundConfiguration.DnsRefreshTimeout,
			PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
		};

		if (boundConfiguration.ConnectionSettings.ConnectionLimit > 0)
			handler.MaxConnectionsPerServer = boundConfiguration.ConnectionSettings.ConnectionLimit;

		// Keep idle connections alive through load balancers that drop silent ones, and notice a dead peer.
		var keepAliveTime = TimeSpan.FromMilliseconds(boundConfiguration.KeepAliveTime);
		var keepAliveInterval = TimeSpan.FromMilliseconds(boundConfiguration.KeepAliveInterval);
		handler.ConnectCallback = (context, cancellationToken) => KeepAliveSockets.ConnectAsync(context, keepAliveTime, keepAliveInterval, cancellationToken);

		ConfigureProxy(handler, boundConfiguration);
		ConfigureSslOptions(handler, boundConfiguration);

		return handler;
	}

	private static void ConfigureProxy(System.Net.Http.SocketsHttpHandler handler, BoundConfiguration boundConfiguration)
	{
		if (!boundConfiguration.ProxyAddress.IsNullOrEmpty())
		{
			var uri = new Uri(boundConfiguration.ProxyAddress!);
			var proxy = new WebProxy(uri);
			if (!string.IsNullOrEmpty(boundConfiguration.ProxyUsername))
				proxy.Credentials = new NetworkCredential(boundConfiguration.ProxyUsername, boundConfiguration.ProxyPassword);
			handler.Proxy = proxy;
		}
		else if (boundConfiguration.DisableAutomaticProxyDetection)
			handler.UseProxy = false;
	}

	private void ConfigureSslOptions(System.Net.Http.SocketsHttpHandler handler, BoundConfiguration boundConfiguration)
	{
		var callback = boundConfiguration.ConnectionSettings?.ServerCertificateValidationCallback;
		if (callback != null)
		{
			handler.SslOptions.RemoteCertificateValidationCallback = (sender, cert, chain, errors) => callback(sender, cert!, chain!, errors);
		}
		else if (!string.IsNullOrEmpty(boundConfiguration.ConnectionSettings?.CertificateFingerprint))
		{
			handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, chain, _) =>
			{
				if (certificate is null && chain is null) return false;

			_expectedCertificateFingerprint ??= CertificateHelpers.ComparableFingerprint(boundConfiguration.ConnectionSettings!.CertificateFingerprint!);

			if (chain is not null)
				{
					foreach (var element in chain.ChainElements)
					{
						if (CertificateHelpers.ValidateCertificateFingerprint(element.Certificate, _expectedCertificateFingerprint))
							return true;
					}
				}
			return CertificateHelpers.ValidateCertificateFingerprint(certificate!, _expectedCertificateFingerprint);
		};
	}

	if (boundConfiguration.ClientCertificates != null)
	{
		handler.SslOptions.ClientCertificates ??= new System.Security.Cryptography.X509Certificates.X509CertificateCollection();
			handler.SslOptions.ClientCertificates.AddRange(boundConfiguration.ClientCertificates);
		}
	}
#endif

	private HttpMessageHandler CreateLegacyHttpClientHandler(BoundConfiguration boundConfiguration)
	{
		var handler = new HttpClientHandler { AutomaticDecompression = boundConfiguration.HttpCompression ? GZip | Deflate : None, };

		// same limit as desktop clr
		if (boundConfiguration.ConnectionSettings.ConnectionLimit > 0)
		{
			try
			{
				handler.MaxConnectionsPerServer = boundConfiguration.ConnectionSettings.ConnectionLimit;
			}
			catch (MissingMethodException e)
			{
				throw new Exception(MissingConnectionLimitMethodError, e);
			}
			catch (PlatformNotSupportedException e)
			{
				throw new Exception(MissingConnectionLimitMethodError, e);
			}
		}

		if (!boundConfiguration.ProxyAddress.IsNullOrEmpty())
		{
			var uri = new Uri(boundConfiguration.ProxyAddress!);
			var proxy = new WebProxy(uri);
			if (!string.IsNullOrEmpty(boundConfiguration.ProxyUsername))
			{
				var credentials = new NetworkCredential(boundConfiguration.ProxyUsername, boundConfiguration.ProxyPassword);
				proxy.Credentials = credentials;
			}
			handler.Proxy = proxy;
		}
		else if (boundConfiguration.DisableAutomaticProxyDetection)
			handler.UseProxy = false;

		var callback = boundConfiguration.ConnectionSettings?.ServerCertificateValidationCallback;
		if (callback != null && handler.ServerCertificateCustomValidationCallback == null)
			handler.ServerCertificateCustomValidationCallback = callback!;
		else if (!string.IsNullOrEmpty(boundConfiguration.ConnectionSettings?.CertificateFingerprint))
		{
			handler.ServerCertificateCustomValidationCallback = (request, certificate, chain, policyErrors) =>
			{
				if (certificate is null && chain is null)
					return false;

				// The "cleaned", expected fingerprint is cached to avoid repeated cost of converting it to a comparable form.
				_expectedCertificateFingerprint ??= CertificateHelpers.ComparableFingerprint(boundConfiguration.ConnectionSettings!.CertificateFingerprint!);

				if (chain is not null)
				{
					foreach (var element in chain.ChainElements)
					{
						if (CertificateHelpers.ValidateCertificateFingerprint(element.Certificate, _expectedCertificateFingerprint))
							return true;
					}
				}

				// Otherwise, check the certificate
				return CertificateHelpers.ValidateCertificateFingerprint(certificate!, _expectedCertificateFingerprint);
			};
		}

		if (boundConfiguration.ClientCertificates != null)
		{
			handler.ClientCertificateOptions = ClientCertificateOption.Manual;
			handler.ClientCertificates.AddRange(boundConfiguration.ClientCertificates);
		}

		return handler;
	}

	private string ComparableFingerprint(string fingerprint)
	{
		var finalFingerprint = fingerprint;

		if (fingerprint.IndexOf(':') >= 0)
			finalFingerprint = fingerprint.Replace(":", string.Empty);

		return finalFingerprint;
	}

	/// <summary>
	/// Creates an instance of <see cref="HttpRequestMessage" /> using the <paramref name="boundConfiguration" />.
	/// This method is virtual so subclasses of <see cref="HttpRequestInvoker" /> can modify the instance if needed.
	/// </summary>
	/// <param name="endpoint">An object describing where we want to call out to</param>
	/// <param name="boundConfiguration">An object describing how we want to call out to</param>
	/// <param name="isAsync"></param>
	/// <exception cref="Exception">
	/// Can throw if <see cref="ITransportConfiguration.ConnectionLimit" /> is set but the platform does
	/// not allow this to be set on <see cref="HttpClientHandler.MaxConnectionsPerServer" />
	/// </exception>
	internal HttpRequestMessage CreateHttpRequestMessage(Endpoint endpoint, BoundConfiguration boundConfiguration, bool isAsync)
	{
		var request = CreateRequestMessage(endpoint, boundConfiguration, isAsync);
		SetAuthenticationIfNeeded(endpoint, boundConfiguration, request);
		return request;
	}

	/// <summary> Isolated hook for subclasses to set authentication on <paramref name="requestMessage" /> </summary>
	/// <param name="requestMessage">The instance of <see cref="HttpRequestMessage" /> that needs authentication details</param>
	/// <param name="endpoint">An object describing where we want to call out to</param>
	/// <param name="boundConfiguration">An object describing how we want to call out to</param>
	internal void SetAuthenticationIfNeeded(Endpoint endpoint, BoundConfiguration boundConfiguration, HttpRequestMessage requestMessage)
	{
		//If user manually specifies an Authorization Header give it preference
		if (
			boundConfiguration.Headers != null && boundConfiguration.Headers.HasKeys() && Enumerable.Contains(
				boundConfiguration.Headers.AllKeys,
				"Authorization",
				StringComparer.OrdinalIgnoreCase
			)
		)
		{
			var header = AuthenticationHeaderValue.Parse(boundConfiguration.Headers["Authorization"]!);
			requestMessage.Headers.Authorization = header;
			return;
		}

		SetConfiguredAuthenticationHeaderIfNeeded(endpoint, boundConfiguration, requestMessage);
	}

	private static void SetConfiguredAuthenticationHeaderIfNeeded(Endpoint endpoint, BoundConfiguration boundConfiguration, HttpRequestMessage requestMessage)
	{
		// Basic auth credentials take the following precedence (highest -> lowest):
		// 1 - Specified with the URI (highest precedence)
		// 2 - Specified on the request
		// 3 - Specified at the global TransportClientSettings level (lowest precedence)

		string? parameters = null;
		string? scheme = null;
		if (!endpoint.Uri.UserInfo.IsNullOrEmpty())
		{
			parameters = BasicAuthentication.GetBase64String(Uri.UnescapeDataString(endpoint.Uri.UserInfo));
			scheme = BasicAuthentication.BasicAuthenticationScheme;
		}
		else if (boundConfiguration.AuthenticationHeader != null && boundConfiguration.AuthenticationHeader.TryGetAuthorizationParameters(out var v))
		{
			parameters = v;
			scheme = boundConfiguration.AuthenticationHeader.AuthScheme;
		}

		if (parameters.IsNullOrEmpty())
			return;

		requestMessage.Headers.Authorization = new AuthenticationHeaderValue(scheme!, parameters);
	}

	// The headers that HttpClient keeps on the content, not on the request. <c>Content-Type</c> and <c>Content-Length</c> are the transport's own.
	private static readonly string[] ContentHeaders =
	[
		"Content-Encoding",
		"Content-Language",
		"Content-Location",
		"Content-MD5",
		"Content-Disposition",
		"Content-Range",
		"Expires",
		"Last-Modified",
		"Allow"
	];

	/// <summary>
	/// A header of the caller that belongs to the content, such as <c>Content-Encoding</c> of a body that is compressed already, is refused by the headers of
	/// the request message and was dropped without a word. It goes on the content, unless the transport set it there itself.
	/// </summary>
	private static void ApplyContentHeaders(HttpRequestMessage message, BoundConfiguration boundConfiguration)
	{
		if (message.Content is not { } content || boundConfiguration.Headers is not { } headers)
			return;

		foreach (var name in ContentHeaders)
		{
			if (headers.GetValues(name) is { } values && !content.Headers.Contains(name))
				_ = content.Headers.TryAddWithoutValidation(name, values);
		}
	}

	private static readonly char[] LineBreaks = ['\r', '\n'];

	private static HttpRequestMessage CreateRequestMessage(Endpoint endpoint, BoundConfiguration boundConfiguration, bool isAsync)
	{
		var method = ConvertHttpMethod(endpoint.Method);
		var requestMessage = new HttpRequestMessage(method, endpoint.Uri);

		if (boundConfiguration.Headers != null)
		{
			foreach (string key in boundConfiguration.Headers)
				_ = requestMessage.Headers.TryAddWithoutValidation(key, boundConfiguration.Headers.GetValues(key)!);
		}

		_ = requestMessage.Headers.TryAddWithoutValidation("Accept", boundConfiguration.Accept);

		// The user agent is added as the string it is, like the headers around it. Parsing it into its products and comment (UserAgent.TryParseAdd)
		// cost about 880 B per request to send the same bytes. The string is ours and holds no line break; one that did would be refused by the
		// parser as it was, and is left out here.
		var userAgent = boundConfiguration.UserAgent?.ToString();
		if (!string.IsNullOrWhiteSpace(userAgent) && userAgent!.IndexOfAny(LineBreaks) < 0)
		{
			// ours replaces a user agent the caller put in the custom headers
			if (boundConfiguration.Headers != null)
				_ = requestMessage.Headers.Remove("User-Agent");

			_ = requestMessage.Headers.TryAddWithoutValidation("User-Agent", userAgent);
		}

		if (!boundConfiguration.RunAs.IsNullOrEmpty())
			requestMessage.Headers.Add(BoundConfiguration.RunAsSecurityHeader, boundConfiguration.RunAs);

		if (boundConfiguration.MetaHeaderProvider is not null)
		{
			foreach (var producer in boundConfiguration.MetaHeaderProvider.Producers)
			{
				var value = producer.ProduceHeaderValue(boundConfiguration, isAsync);

				if (!string.IsNullOrEmpty(value))
					_ = requestMessage.Headers.TryAddWithoutValidation(producer.HeaderName, value);
			}
		}

		return requestMessage;
	}

	/// <summary>
	/// True when the request body is a byte array that is sent exactly as it is: nothing has to be written, buffered or
	/// compressed. The array then is the content; copying it into a pooled (or, by default, a plain growing) stream first
	/// cost a second copy of the body on every request, about 65 KB for a 64 KB body.
	/// </summary>
	private static bool SendsBytesVerbatim(BoundConfiguration boundConfiguration, PostData postData) =>
		!boundConfiguration.HttpCompression && postData.Type == PostType.ByteArray && postData.WrittenBytes is not null;

	private static ByteArrayContent ByteContentFor(BoundConfiguration boundConfiguration, PostData postData)
	{
		var content = new ByteArrayContent(postData.WrittenBytes!);
		_ = content.Headers.TryAddWithoutValidation("Content-Type", boundConfiguration.ContentType);
		return content;
	}

	private static void SetContent(HttpRequestMessage message, BoundConfiguration boundConfiguration, PostData postData)
	{
		if (boundConfiguration.TransferEncodingChunked)
		{
			message.Content = new BoundConfigurationContent(boundConfiguration, postData);
			return;
		}

		if (TrySetVerbatimContent(message, boundConfiguration, postData))
			return;

		var stream = boundConfiguration.MemoryStreamFactory.Create();
		if (boundConfiguration.HttpCompression)
		{
			using var zipStream = new GZipStream(stream, CompressionMode.Compress, true);
			postData.Write(zipStream, boundConfiguration.ConnectionSettings, boundConfiguration.DisableDirectStreaming);
		}
		else
			postData.Write(stream, boundConfiguration.ConnectionSettings, boundConfiguration.DisableDirectStreaming);

		SetBufferedContent(message, boundConfiguration, postData, stream);
	}

	// The same as SetContent, differing only in the awaits and in handing the cancellation token to chunked content.
	// Everything that is not a write lives in the two helpers they share, so the two cannot drift apart.
	private static async Task SetContentAsync(
		HttpRequestMessage message,
		BoundConfiguration boundConfiguration,
		PostData postData,
		CancellationToken cancellationToken
	)
	{
		if (boundConfiguration.TransferEncodingChunked)
		{
			message.Content = new BoundConfigurationContent(boundConfiguration, postData, cancellationToken);
			return;
		}

		if (TrySetVerbatimContent(message, boundConfiguration, postData))
			return;

		var stream = boundConfiguration.MemoryStreamFactory.Create();
		if (boundConfiguration.HttpCompression)
		{
			using var zipStream = new GZipStream(stream, CompressionMode.Compress, true);
			await postData.WriteAsync(
				zipStream,
				boundConfiguration.ConnectionSettings,
				boundConfiguration.DisableDirectStreaming,
				cancellationToken
			).ConfigureAwait(false);
		}
		else
			await postData.WriteAsync(
				stream,
				boundConfiguration.ConnectionSettings,
				boundConfiguration.DisableDirectStreaming,
				cancellationToken
			).ConfigureAwait(false);

		SetBufferedContent(message, boundConfiguration, postData, stream);
	}

	/// <summary>Sends a byte-array body as it is when nothing transforms it (see <see cref="SendsBytesVerbatim"/>).</summary>
	private static bool TrySetVerbatimContent(HttpRequestMessage message, BoundConfiguration boundConfiguration, PostData postData)
	{
		if (!SendsBytesVerbatim(boundConfiguration, postData))
			return false;

		message.Content = ByteContentFor(boundConfiguration, postData);
		return true;
	}

	/// <summary>Turns a body that has been written into <paramref name="stream"/> into the request's content and headers.</summary>
	private static void SetBufferedContent(HttpRequestMessage message, BoundConfiguration boundConfiguration, PostData postData, MemoryStream stream)
	{
		// the written bytes are uncompressed, so can only be used when http compression isn't used
		if (boundConfiguration.DisableDirectStreaming && !boundConfiguration.HttpCompression)
		{
			// an empty body never writes anything, so there may be no bytes to replay
			message.Content = new ByteArrayContent(postData.WrittenBytes ?? []);
			stream.Dispose();
		}
		else
		{
			stream.Position = 0;
			message.Content = new StreamContent(stream);
		}

		if (boundConfiguration.HttpCompression)
			message.Content.Headers.ContentEncoding.Add("gzip");

		_ = message.Content.Headers.TryAddWithoutValidation("Content-Type", boundConfiguration.ContentType);
	}

	private static System.Net.Http.HttpMethod ConvertHttpMethod(HttpMethod httpMethod) => httpMethod switch
	{
		HttpMethod.GET => System.Net.Http.HttpMethod.Get,
		HttpMethod.POST => System.Net.Http.HttpMethod.Post,
		HttpMethod.PUT => System.Net.Http.HttpMethod.Put,
		HttpMethod.DELETE => System.Net.Http.HttpMethod.Delete,
		HttpMethod.HEAD => System.Net.Http.HttpMethod.Head,
		_ => throw new ArgumentException("Invalid value for HttpMethod", nameof(httpMethod)),
	};

	/// <summary> Allows subclasses to dispose of managed resources </summary>
	public virtual void DisposeManagedResources()
	{ }
	/// <inheritdoc />
	public void Dispose()
	{
		HttpClientFactory.Dispose();
		DisposeManagedResources();
		GC.SuppressFinalize(this);
	}
}
#endif
