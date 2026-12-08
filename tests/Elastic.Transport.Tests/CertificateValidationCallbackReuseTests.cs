// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;

#pragma warning disable CS0618 // HttpWebRequestInvoker is obsolete outside .NET Framework, where it is the default invoker
#pragma warning disable SYSLIB0014 // WebRequest is obsolete on modern .NET

namespace Elastic.Transport.Tests;

/// <summary>
/// On .NET Framework the HTTPS connection group of a request includes its certificate validation callback's target object.
/// A new delegate per request puts every request in its own connection group, so no connection is ever reused
/// (https://github.com/elastic/elastic-transport-net/issues/347). Requests of one configuration must share one delegate.
/// </summary>
public class CertificateValidationCallbackReuseTests
{
	private static readonly Endpoint Endpoint = new(new EndpointPath(HttpMethod.GET, "/"), new Node(new Uri("https://localhost:9200")));

	private sealed class Invoker : HttpWebRequestInvoker
	{
		public HttpWebRequest Create(BoundConfiguration bound) => CreateHttpWebRequest(Endpoint, bound, null, false);
	}

	private static (RemoteCertificateValidationCallback First, RemoteCertificateValidationCallback Second) TwoRequests(TransportConfiguration settings)
	{
		var invoker = new Invoker();
		var first = invoker.Create(new BoundConfiguration(settings, null)).ServerCertificateValidationCallback;
		var second = invoker.Create(new BoundConfiguration(settings, new RequestConfiguration { MaxRetries = 1 })).ServerCertificateValidationCallback;

		_ = first.Should().NotBeNull();
		_ = second.Should().NotBeNull();
		return (first!, second!);
	}

	[Test]
	public void RequestsShareOneDelegateForAConfiguredCallback()
	{
		var calls = 0;
		var settings = new TransportConfiguration(new Uri("https://localhost:9200"))
		{
			ServerCertificateValidationCallback = (_, _, _, errors) =>
			{
				calls++;
				return errors == SslPolicyErrors.None;
			}
		};

		var (first, second) = TwoRequests(settings);

		_ = second.Should().BeSameAs(first);
		_ = second.Target.Should().BeSameAs(first.Target);

		// The shared delegate still calls the configured callback and returns its answer.
		_ = first(this, null!, null!, SslPolicyErrors.None).Should().BeTrue();
		_ = first(this, null!, null!, SslPolicyErrors.RemoteCertificateNameMismatch).Should().BeFalse();
		_ = calls.Should().Be(2);
	}

	[Test]
	public void RequestsShareOneDelegateForAConfiguredFingerprint()
	{
		var settings = new TransportConfiguration(new Uri("https://localhost:9200")) { CertificateFingerprint = "AB:CD:EF" };

		var (first, second) = TwoRequests(settings);

		// .NET Framework names the connection group after the delegate's target and method.
		_ = second.Target.Should().BeSameAs(first.Target);
		_ = second.Method.Should().BeSameAs(first.Method);

		// No certificate and no chain is still rejected.
		_ = first(this, null, null, SslPolicyErrors.None).Should().BeFalse();
	}

	private static X509Certificate2 SelfSigned(string subject)
	{
		using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
		return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
	}

	// SHA-256 of the certificate, as "AB-CD-..."
	private static string Fingerprint(X509Certificate2 certificate)
	{
#if NET
		return BitConverter.ToString(SHA256.HashData(certificate.RawData));
#else
		using var sha256 = SHA256.Create();
		return BitConverter.ToString(sha256.ComputeHash(certificate.RawData));
#endif
	}

	private static bool ValidateWithFingerprint(string fingerprint, X509Certificate2 certificate)
	{
		var settings = new TransportConfiguration(new Uri("https://localhost:9200")) { CertificateFingerprint = fingerprint };
		var callback = new Invoker().Create(new BoundConfiguration(settings, null)).ServerCertificateValidationCallback;
		return callback!(new object(), certificate, null, SslPolicyErrors.None);
	}

	[Test]
	public void TheFingerprintCheckAcceptsTheMatchingCertificateAndRejectsAnother()
	{
		using var certificate = SelfSigned("CN=expected");
		using var other = SelfSigned("CN=other");
		var fingerprint = Fingerprint(certificate);

		_ = ValidateWithFingerprint(fingerprint.Replace("-", ":"), certificate).Should().BeTrue();
		_ = ValidateWithFingerprint(fingerprint.Replace("-", string.Empty), certificate).Should().BeTrue();
		_ = ValidateWithFingerprint(Fingerprint(other).Replace("-", ":"), certificate).Should().BeFalse();
	}

	[Test]
	public void DifferentCallbacksGetDifferentDelegates()
	{
		var invoker = new Invoker();
		var a = new TransportConfiguration(new Uri("https://localhost:9200")) { ServerCertificateValidationCallback = (_, _, _, _) => true };
		var b = new TransportConfiguration(new Uri("https://localhost:9200")) { ServerCertificateValidationCallback = (_, _, _, _) => false };

		var forA = invoker.Create(new BoundConfiguration(a, null)).ServerCertificateValidationCallback;
		var forB = invoker.Create(new BoundConfiguration(b, null)).ServerCertificateValidationCallback;

		_ = forA.Should().NotBeSameAs(forB);
		_ = forA!(this, null!, null!, SslPolicyErrors.None).Should().BeTrue();
		_ = forB!(this, null!, null!, SslPolicyErrors.None).Should().BeFalse();
	}

	[Test]
	public void NoCallbackAndNoFingerprintLeavesTheRequestAlone()
	{
		var request = new Invoker().Create(new BoundConfiguration(new TransportConfiguration(new Uri("https://localhost:9200")), null));

		_ = request.ServerCertificateValidationCallback.Should().BeNull();
	}
}
