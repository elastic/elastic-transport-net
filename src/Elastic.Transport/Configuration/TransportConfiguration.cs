// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Elastic.Transport.Products;

namespace Elastic.Transport;

/// <summary>
/// Allows you to control how <see cref="ITransport{TConfiguration}"/> behaves and where/how it connects to Elastic Stack products
/// </summary>
public record TransportConfiguration : ITransportConfiguration, IHasPipelineProvider
{
	//public static MemoryStreamFactory Default { get; } = RecyclableMemoryStreamFactory.Default;
	// ReSharper disable once RedundantNameQualifier
	/// <summary>
	/// The default memory stream factory if none is configured on <see cref="ITransportConfiguration.MemoryStreamFactory"/>
	/// </summary>
	public static MemoryStreamFactory DefaultMemoryStreamFactory { get; } =
	// A plain MemoryStream on purpose: it is the least surprising. A pool keeps memory for reuse, which is exactly what
	// a memory dump of a healthy application then shows, and people read that as the library leaking. Opt in to pooling
	// with RecyclableMemoryStreamFactory when large bodies make it worth it.
	Transport.DefaultMemoryStreamFactory.Default;

	/// <summary>
	/// The default timeout before a TCP connection is forcefully recycled so that DNS updates come through
	/// Defaults to 5 minutes.
	/// </summary>
	public static readonly TimeSpan DefaultDnsRefreshTimeout = TimeSpan.FromMinutes(5);

	/// <summary>
	/// The default concurrent connection limit for outgoing http requests: none (<see cref="int.MaxValue"/>).
	/// <para>
	/// The limit used to be 80, and a very low one for the curl based handler of early .NET Core, which bled TCP connections
	/// (https://github.com/dotnet/runtime/issues/22366). That handler is gone, and a limit is itself a throughput cap: requests over it
	/// wait inside the handler, that wait counts against <see cref="IRequestConfiguration.RequestTimeout"/>, and a timeout there is
	/// indistinguishable from a node that does not answer. Set <see cref="ITransportConfiguration.ConnectionLimit"/> to bound it.
	/// </para>
	/// <para>
	/// It is an explicit value, rather than "not set", because .NET Framework's <c>ServicePoint</c> allows only 2 connections per host
	/// until a limit is set.
	/// </para>
	/// </summary>
	public static readonly int DefaultConnectionLimit = int.MaxValue;

	/// <summary>
	/// Creates a new instance of <see cref="TransportConfiguration"/>
	/// </summary>
	/// <param name="uri">The root of the Elastic stack product node we want to connect to. Defaults to http://localhost:9200</param>
	/// <param name="productRegistration"><inheritdoc cref="ProductRegistration" path="/summary"/></param>
	public TransportConfiguration(Uri? uri = null, ProductRegistration? productRegistration = null) : this(
			new SingleNodePool(uri ?? new Uri("http://localhost:9200")),
			productRegistration: productRegistration
		)
	{ }

	/// <summary>
	/// Sets up the client to communicate to Elastic Cloud using <paramref name="cloudId"/>,
	/// <para><see cref="CloudNodePool"/> documentation for more information on how to obtain your Cloud Id</para>
	/// </summary>
	public TransportConfiguration(string cloudId, BasicAuthentication credentials, ProductRegistration? productRegistration = null) : this(
			new CloudNodePool(cloudId, credentials),
			productRegistration: productRegistration
		)
	{ }

	/// <summary>
	/// Sets up the client to communicate to Elastic Cloud using <paramref name="cloudId"/>,
	/// targeting the specified <paramref name="service"/>.
	/// <para><see cref="CloudNodePool"/> documentation for more information on how to obtain your Cloud Id</para>
	/// </summary>
	public TransportConfiguration(
		string cloudId,
		BasicAuthentication credentials,
		CloudService service,
		ProductRegistration? productRegistration = null
	) : this(new CloudNodePool(cloudId, credentials, service), productRegistration: productRegistration)
	{ }

	/// <summary>
	/// Sets up the client to communicate to Elastic Cloud using <paramref name="cloudId"/>,
	/// <para><see cref="CloudNodePool"/> documentation for more information on how to obtain your Cloud Id</para>
	/// </summary>
	public TransportConfiguration(string cloudId, ApiKey credentials, ProductRegistration? productRegistration = null) : this(
			new CloudNodePool(cloudId, credentials),
			productRegistration: productRegistration
		)
	{ }

	/// <summary>
	/// Sets up the client to communicate to Elastic Cloud using <paramref name="cloudId"/>,
	/// targeting the specified <paramref name="service"/>.
	/// <para><see cref="CloudNodePool"/> documentation for more information on how to obtain your Cloud Id</para>
	/// </summary>
	public TransportConfiguration(string cloudId, ApiKey credentials, CloudService service, ProductRegistration? productRegistration = null) : this(
			new CloudNodePool(cloudId, credentials, service),
			productRegistration: productRegistration
		)
	{ }

	/// <summary> Sets up the client to communicate to Elastic Cloud.</summary>
	public TransportConfiguration(Uri cloudEndpoint, BasicAuthentication credentials, ProductRegistration? productRegistration = null) : this(
			new CloudNodePool(cloudEndpoint, credentials),
			productRegistration: productRegistration
		)
	{ }

	/// <summary> Sets up the client to communicate to Elastic Cloud. </summary>
	public TransportConfiguration(Uri cloudEndpoint, ApiKey credentials, ProductRegistration? productRegistration = null) : this(
			new CloudNodePool(cloudEndpoint, credentials),
			productRegistration: productRegistration
		)
	{ }

	/// <summary> <inheritdoc cref="TransportConfigurationDescriptor" path="/summary"/></summary>
	/// <param name="nodePool"><inheritdoc cref="NodePool" path="/summary"/></param>
	/// <param name="requestInvoker"><inheritdoc cref="IRequestInvoker" path="/summary"/></param>
	/// <param name="serializer"><inheritdoc cref="Serializer" path="/summary"/></param>
	/// <param name="productRegistration"><inheritdoc cref="ProductRegistration" path="/summary"/></param>
	public TransportConfiguration(
		NodePool nodePool,
		IRequestInvoker? requestInvoker = null,
		Serializer? serializer = null,
		ProductRegistration? productRegistration = null
	)
	{
		//non init properties
		NodePool = nodePool;
		RequestInvoker = requestInvoker ?? new HttpRequestInvoker();
		ProductRegistration = productRegistration ?? DefaultProductRegistration.Default;
		RequestResponseSerializer = serializer ?? new LowLevelRequestResponseSerializer();
		DateTimeProvider = nodePool.DateTimeProvider;
		MetaHeaderProvider = productRegistration?.MetaHeaderProvider;
		UrlFormatter = new UrlFormatter(this);

		PipelineProvider = DefaultRequestPipelineFactory.Default;

		Accept = productRegistration?.DefaultContentType;
		ConnectionLimit = DefaultConnectionLimit;
		DnsRefreshTimeout = DefaultDnsRefreshTimeout;
		MemoryStreamFactory = DefaultMemoryStreamFactory;
		SniffsOnConnectionFault = true;
		SniffsOnStartup = true;
		SniffInformationLifeSpan = TimeSpan.FromHours(1);

		StatusCodeToResponseSuccess = ProductRegistration.HttpStatusCodeClassifier;
		UserAgent = UserAgent.Create(ProductRegistration.Name, ProductRegistration.GetType());

		if (nodePool is CloudNodePool cloudPool)
		{
			Authentication = cloudPool.AuthenticationHeader;
			EnableHttpCompression = true;
		}

		ResponseHeadersToParse = new HeadersList(ProductRegistration.ResponseHeadersToParse);
	}

	/// Expert usage: Create a new transport configuration based of a previously configured instance
	public TransportConfiguration(ITransportConfiguration config)
	{
		Verify.NotNull(config);

		// it's important url formatter is repointed to the new instance of ITransportConfiguration
		UrlFormatter = new UrlFormatter(this);

		Accept = config.Accept;
		AllowedStatusCodes = config.AllowedStatusCodes;
		Authentication = config.Authentication;
		BootstrapLock = config.BootstrapLock;
		CertificateFingerprint = config.CertificateFingerprint;
		ClientCertificates = config.ClientCertificates;
		ConnectionLimit = config.ConnectionLimit;
		ContentType = config.ContentType;
		DateTimeProvider = config.DateTimeProvider ?? DefaultDateTimeProvider.Default;
		DeadTimeout = config.DeadTimeout;
		DisableAuditTrail = config.DisableAuditTrail;
		DisableAutomaticProxyDetection = config.DisableAutomaticProxyDetection;
		DisableDirectStreaming = config.DisableDirectStreaming;
		DisableMetaHeader = config.DisableMetaHeader;
		DisablePings = config.DisablePings;
		DisableSniff = config.DisableSniff;
		DnsRefreshTimeout = config.DnsRefreshTimeout;
		EnableHttpCompression = config.EnableHttpCompression;
		EnableTcpStats = config.EnableTcpStats;
		EnableThreadPoolStats = config.EnableThreadPoolStats;
		ForceNode = config.ForceNode;
		Headers = config.Headers;
		HttpPipeliningEnabled = config.HttpPipeliningEnabled;
		KeepAliveInterval = config.KeepAliveInterval;
		KeepAliveTime = config.KeepAliveTime;
		MaxDeadTimeout = config.MaxDeadTimeout;
		MaxRetries = config.MaxRetries;
		MaxRetryTimeout = config.MaxRetryTimeout;
		MemoryStreamFactory = config.MemoryStreamFactory;
		NodePool = config.NodePool;
		NodePredicate = config.NodePredicate;
		OnRequestCompleted = config.OnRequestCompleted;
		OnNodeStateChanged = config.OnNodeStateChanged;
		OnConfigurationBound = config.OnConfigurationBound;
		OpaqueId = config.OpaqueId;
		ParseAllHeaders = config.ParseAllHeaders;
		PingTimeout = config.PingTimeout;
		PipelineProvider = (config as IHasPipelineProvider)?.PipelineProvider ?? DefaultRequestPipelineFactory.Default;
		PrettyJson = config.PrettyJson;
		ProductRegistration = config.ProductRegistration;
		ProxyAddress = config.ProxyAddress;
		ProxyPassword = config.ProxyPassword;
		ProxyUsername = config.ProxyUsername;
		QueryStringParameters = config.QueryStringParameters;
		RequestInvoker = config.RequestInvoker;
		RequestMetaData = config.RequestMetaData;
		RequestResponseSerializer = config.RequestResponseSerializer;
		RequestTimeout = config.RequestTimeout;
		ResponseHeadersToParse = config.ResponseHeadersToParse;
		RunAs = config.RunAs;
		ServerCertificateValidationCallback = config.ServerCertificateValidationCallback;
		SkipDeserializationForStatusCodes = config.SkipDeserializationForStatusCodes;
		SniffInformationLifeSpan = config.SniffInformationLifeSpan;
		SniffsOnConnectionFault = config.SniffsOnConnectionFault;
		SniffsOnStartup = config.SniffsOnStartup;
		StatusCodeToResponseSuccess = config.StatusCodeToResponseSuccess;
		ThrowExceptions = config.ThrowExceptions;
		TransferEncodingChunked = config.TransferEncodingChunked;
		UserAgent = config.UserAgent ?? UserAgent.Create(config.ProductRegistration.Name, config.ProductRegistration.GetType());
	}

	/// <summary>
	/// Turns on settings that aid in debugging like DisableDirectStreaming() and PrettyJson()
	/// so that the original request and response JSON can be inspected. It also always asks the server for the full stack trace on errors
	/// </summary>
	public virtual bool DebugMode
	{
		get => PrettyJson;
		init
		{
			PrettyJson = value;
			DisableDirectStreaming = value;
			EnableTcpStats = value;
			EnableThreadPoolStats = value;
		}
	}

	/// <inheritdoc />
	public NodePool NodePool { get; }
	/// <inheritdoc />
	public ProductRegistration ProductRegistration { get; }
	/// <inheritdoc />
	public SemaphoreSlim BootstrapLock { get; } = new(1, 1);
	/// <inheritdoc />
	public IRequestInvoker RequestInvoker { get; }
	/// <inheritdoc />
	public Serializer RequestResponseSerializer { get; }
	/// <inheritdoc />
	public DateTimeProvider DateTimeProvider { get; }

	internal RequestPipelineFactory PipelineProvider { get; init; }

	RequestPipelineFactory? IHasPipelineProvider.PipelineProvider => PipelineProvider;

	/// <inheritdoc />
	// ReSharper disable UnusedAutoPropertyAccessor.Global
	public string? Accept { get; }
	/// <inheritdoc />
	public IReadOnlyCollection<int>? AllowedStatusCodes { get; init; }
	/// <inheritdoc />
	public AuthorizationHeader? Authentication { get; init; }
	/// <inheritdoc />
	public X509CertificateCollection? ClientCertificates { get; init; }
	/// <inheritdoc />
	public string? ContentType { get; init; }
	/// <inheritdoc />
	public bool? DisableDirectStreaming { get; init; }
	/// <inheritdoc />
	public bool? DisableAuditTrail { get; init; }
	/// <inheritdoc />
	public bool? DisablePings { get; init; }
	/// <inheritdoc />
	public bool? DisableSniff { get; init; }
	/// <inheritdoc />
	public bool? HttpPipeliningEnabled { get; init; }
	/// <inheritdoc />
	public bool? EnableHttpCompression { get; init; }
	/// <inheritdoc />
	public Uri? ForceNode { get; init; }
	/// <inheritdoc />
	public int? MaxRetries { get; init; }
	/// <inheritdoc />
	public TimeSpan? MaxRetryTimeout { get; init; }
	/// <inheritdoc />
	public string? OpaqueId { get; init; }
	/// <inheritdoc />
	public bool? ParseAllHeaders { get; init; }
	/// <inheritdoc />
	public TimeSpan? PingTimeout { get; init; }
	/// <inheritdoc />
	public TimeSpan? RequestTimeout { get; init; }
	/// <inheritdoc />
	public HeadersList? ResponseHeadersToParse { get; init; }
	/// <inheritdoc />
	public string? RunAs { get; init; }
	/// <inheritdoc />
	public bool? ThrowExceptions { get; init; }
	/// <inheritdoc />
	public bool? TransferEncodingChunked { get; init; }
	/// <inheritdoc />
	public NameValueCollection? Headers { get; init; }
	/// <inheritdoc />
	public bool? EnableTcpStats { get; init; }
	/// <inheritdoc />
	public bool? EnableThreadPoolStats { get; init; }
	/// <inheritdoc />
	public RequestMetaData? RequestMetaData { get; init; }

	/// <inheritdoc cref="IDisposable.Dispose()"/>>
	public void Dispose()
	{
		NodePool.Dispose();
		RequestInvoker.Dispose();
		BootstrapLock.Dispose();
		GC.SuppressFinalize(this);
	}

	/// <inheritdoc />
	public int ConnectionLimit { get; init; }
	/// <inheritdoc />
	public TimeSpan? DeadTimeout { get; init; }
	/// <inheritdoc />
	public bool DisableAutomaticProxyDetection { get; init; }
	/// <inheritdoc />
	public TimeSpan? KeepAliveInterval { get; init; }
	/// <inheritdoc />
	public TimeSpan? KeepAliveTime { get; init; }
	/// <inheritdoc />
	public TimeSpan? MaxDeadTimeout { get; init; }
	/// <inheritdoc />
	public MemoryStreamFactory MemoryStreamFactory { get; init; }
	/// <inheritdoc />
	public Func<Node, bool>? NodePredicate { get; init; }
	/// <inheritdoc />
	public Action<ApiCallDetails>? OnRequestCompleted { get; init; }

	/// <inheritdoc />
	public Action<NodeStateChange>? OnNodeStateChanged { get; init; }
	/// <inheritdoc />
	public Action<BoundConfiguration>? OnConfigurationBound { get; init; }
	//TODO URI
	/// <inheritdoc />
	public string? ProxyAddress { get; init; }
	/// <inheritdoc />
	public string? ProxyPassword { get; init; }
	/// <inheritdoc />
	public string? ProxyUsername { get; init; }
	/// <inheritdoc />
	public NameValueCollection? QueryStringParameters { get; init; }
	/// <inheritdoc />
	public Func<object, X509Certificate, X509Chain, SslPolicyErrors, bool>? ServerCertificateValidationCallback { get; init; }
	/// <inheritdoc />
	public string? CertificateFingerprint { get; init; }
	/// <inheritdoc />
	public IReadOnlyCollection<int>? SkipDeserializationForStatusCodes { get; init; }
	/// <inheritdoc />
	public TimeSpan? SniffInformationLifeSpan { get; init; }
	/// <inheritdoc />
	public bool SniffsOnConnectionFault { get; init; }
	/// <inheritdoc />
	public bool SniffsOnStartup { get; init; }
	/// <inheritdoc />
	public UrlFormatter UrlFormatter { get; init; }
	/// <inheritdoc />
	public UserAgent UserAgent { get; init; }
	/// <inheritdoc />
	public Func<HttpMethod, int, bool> StatusCodeToResponseSuccess { get; init; }
	/// <inheritdoc />
	public TimeSpan DnsRefreshTimeout { get; init; }
	/// <inheritdoc />
	public bool PrettyJson { get; init; }
	/// <inheritdoc />
	public MetaHeaderProvider? MetaHeaderProvider { get; init; }
	/// <inheritdoc />
	public bool DisableMetaHeader { get; init; }
	/// <inheritdoc />
	public IReadOnlyCollection<IResponseBuilder> ResponseBuilders { get; init; } = [];
	// ReSharper restore UnusedAutoPropertyAccessor.Global
}
