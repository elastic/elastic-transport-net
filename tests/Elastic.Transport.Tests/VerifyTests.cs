// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Xunit;

namespace Elastic.Transport.Tests;

/// <summary>The argument checks every constructor and factory of the library goes through.</summary>
public class VerifyTests
{
	private static readonly int[] OneItem = [1];

	[Fact]
	public void NotNullReturnsTheArgumentItselfSoAFieldCanBeSetWithIt()
	{
		var stream = new MemoryStream();

		Verify.NotNull(stream).Should().BeSameAs(stream);
	}

	[Fact]
	public void NotNullNamesTheParameterAfterTheExpressionItWasGiven()
	{
		Stream candidate = null;

		var thrown = new Action(() => Verify.NotNull(candidate)).Should().Throw<ArgumentNullException>().Which;

		thrown.ParamName.Should().Be("candidate");
		thrown.Message.Should().Be(new ArgumentNullException("candidate").Message, "the standard message is unchanged");
	}

	[Fact]
	public void NotNullTakesTheNameItIsGivenWhenTheArgumentIsNotAPlainParameter()
	{
		var holder = new { Stream = (Stream)null };

		new Action(() => Verify.NotNull(holder.Stream, paramName: "Stream"))
			.Should().Throw<ArgumentNullException>().WithParameterName("Stream");
	}

	[Fact]
	public void NotNullAddsItsMessageToTheName()
	{
		Action writer = null;

		var thrown = new Action(() => Verify.NotNull(writer, "Both writers are needed")).Should().Throw<ArgumentNullException>().Which;

		thrown.ParamName.Should().Be("writer");
		thrown.Message.Should().StartWith("Both writers are needed");
		thrown.Message.Should().Be(new ArgumentNullException("writer", "Both writers are needed").Message);
	}

	[Fact]
	public void NotEmptyRejectsNullAsNullAndNoItemsAsAnArgumentException()
	{
		IEnumerable<int> missing = null;

		new Action(() => Verify.NotEmpty(missing)).Should().Throw<ArgumentNullException>().WithParameterName("missing");

		var thrown = new Action(() => Verify.NotEmpty(new List<int>())).Should().Throw<ArgumentException>().Which;
		thrown.Should().NotBeOfType<ArgumentNullException>();
		thrown.Message.Should().StartWith("Argument can not be an empty collection");
		thrown.ParamName.Should().Be("new List<int>()", "the expression is the name unless one is given");
	}

	[Fact]
	public void NotEmptyNamesTheCallersParameterWhenTheCheckedValueIsALocalCopy()
	{
		var copy = new List<int>();

		new Action(() => Verify.NotEmpty(copy, "items"))
			.Should().Throw<ArgumentException>().WithParameterName("items");
	}

	[Fact]
	public void NotEmptyAcceptsAnythingWithAnItemAndReadsALazySequenceOnlyToItsFirstItem()
	{
		var read = 0;
		IEnumerable<int> Lazy()
		{
			for (var i = 0; i < 100; i++)
			{
				read++;
				yield return i;
			}
		}

		Verify.NotEmpty(OneItem);
		Verify.NotEmpty(Lazy());

		read.Should().Be(1);
	}
}
