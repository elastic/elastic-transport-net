// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using AwesomeAssertions;
#if !NETFRAMEWORK
using Soenneker.Utils.AutoBogus;
#endif

namespace Elastic.Transport.Tests.Configuration;

public class RequestConfigurationTests
{
	[Test]
	public void CopiesAllDefaults()
	{
		var config = new RequestConfiguration();
		var newConfig = new RequestConfiguration(config);

		_ = config.Should().BeEquivalentTo(newConfig);
	}

	[Test]
	public void SameDefaults()
	{
		IRequestConfiguration config = new RequestConfiguration();
		IRequestConfiguration newConfig = new RequestConfigurationDescriptor();

		_ = config.Should().BeEquivalentTo(newConfig);
	}

#if !NETFRAMEWORK
	[Test]
	public void CopiesAllProperties()
	{
		var autoFaker = new AutoFaker<RequestConfiguration>();
		_ = autoFaker.RuleFor(x => x.ClientCertificates, f => []);

		var config = autoFaker.Generate();
		_ = config.Accept.Should().NotBeEmpty();
		_ = config.ClientCertificates.Should().NotBeNull();

		IRequestConfiguration newConfig = new RequestConfiguration(config);
		_ = config.Should().BeEquivalentTo(newConfig);

		IRequestConfiguration newDescriptor = new RequestConfigurationDescriptor(config);
		_ = config.Should().BeEquivalentTo(newDescriptor);
	}
#endif
}
