using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using AwesomeAssertions.Execution;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;
using WasteRegulatorCaseManagement.Auth;
using WasteRegulatorCaseManagement.Health;
using WasteRegulatorCaseManagement.Test.Notifications;
using WasteRegulatorCaseManagement.Test.TestSupport;
using WasteRegulatorCaseManagement.Utils.Mongo;

namespace WasteRegulatorCaseManagement.Test.Health;

public class SecureHealthEndpointTests
{
	private const string Issuer = "https://test-account.tokens.sts.global.api.aws";
	private const string OtherIssuer = "https://other-account.tokens.sts.global.api.aws";
	private const string OidcUrl = Issuer + "/.well-known/openid-configuration";
	private const string Audience = "waste-packaging-regulators-fe";
	private const string OtherAudience = "other-frontend";
	private const string Subject = "arn:aws:iam::123456789012:role/cdp-caller";

	private static readonly ECDsaSecurityKey s_ecKey = new(ECDsa.Create(ECCurve.NamedCurves.nistP384))
	{
		KeyId = "ec-key",
	};

	internal static SecurityKey EcKey => s_ecKey;

	private static readonly RsaSecurityKey s_rsaKey = new(RSA.Create(2048)) { KeyId = "rsa-key" };

	private static readonly ECDsaSecurityKey s_unknownKey = new(
		ECDsa.Create(ECCurve.NamedCurves.nistP384)
	)
	{
		KeyId = "unknown-key",
	};

	[Fact]
	public async Task Returns_401_with_bearer_challenge_when_no_token_is_sent()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory();
		using var client = factory.CreateClient();

		var response = await client.GetAsync(SecureHealthEndpoints.Path, ct);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
		response.Headers.WwwAuthenticate.Select(h => h.Scheme).Should().Equal("Bearer");
	}

	[Theory]
	[InlineData("Basic dXNlcjpwYXNz")]
	[InlineData("Bearer")]
	[InlineData("Bearer ")]
	[InlineData("Bearer    ")]
	public async Task Returns_401_when_the_authorization_header_carries_no_bearer_token(
		string authorization
	)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory();
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authorization);

		var response = await client.GetAsync(SecureHealthEndpoints.Path, ct);

		response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
	}

	[Theory]
	[InlineData("ES384")]
	[InlineData("RS256")]
	public async Task Returns_200_with_subject_and_audience_for_a_valid_token(string algorithm)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory();
		using var client = factory.CreateClient();
		var key = algorithm == "ES384" ? (SecurityKey)s_ecKey : s_rsaKey;
		client.DefaultRequestHeaders.Authorization = Bearer(CreateToken(key, algorithm));

		var response = await client.GetAsync(SecureHealthEndpoints.Path, ct);
		var body = await response.Content.ReadFromJsonAsync<SecureHealthResponse>(ct);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		body.Should().BeEquivalentTo(new SecureHealthResponse(Subject, Audience));
	}

	[Fact]
	public async Task Head_returns_200_for_a_valid_token()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory();
		using var client = factory.CreateClient();

		using var request = new HttpRequestMessage(HttpMethod.Head, SecureHealthEndpoints.Path);
		request.Headers.Authorization = Bearer(CreateToken(s_ecKey, "ES384"));
		var response = await client.SendAsync(request, ct);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
	}

	[Theory]
	[InlineData("PUT")]
	[InlineData("POST")]
	[InlineData("DELETE")]
	[InlineData("PATCH")]
	[InlineData("TRACE")]
	public async Task Other_verbs_return_405(string verb)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory();
		using var client = factory.CreateClient();

		using var request = new HttpRequestMessage(new HttpMethod(verb), SecureHealthEndpoints.Path);
		request.Headers.Authorization = Bearer(CreateToken(s_ecKey, "ES384"));
		var response = await client.SendAsync(request, ct);

		response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
	}

	public static TheoryData<string> InvalidTokens =>
		[
			"wrong-audience",
			"audience-with-trailing-slash",
			"audience-in-another-case",
			"wrong-issuer",
			"expired",
			"not-yet-valid",
			"unknown-signing-key",
			"tampered-payload",
			"hs256",
			"unsigned",
			"no-expiry",
			"garbage",
		];

	[Theory]
	[MemberData(nameof(InvalidTokens))]
	public async Task Returns_403_problem_for_an_invalid_token(string invalidToken)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory();
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = Bearer(CreateInvalidToken(invalidToken));

		var response = await client.GetAsync(SecureHealthEndpoints.Path, ct);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
		response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
		response.Headers.WwwAuthenticate.Should().BeEmpty();
	}

	[Fact]
	public async Task Returns_503_when_the_issuer_signing_keys_cannot_be_fetched()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory(
			configurationManager: new UnreachableConfigurationManager()
		);
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = Bearer(CreateToken(s_ecKey, "ES384"));

		var response = await client.GetAsync(SecureHealthEndpoints.Path, ct);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
		response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public async Task Audience_defaults_when_not_configured(string? configuredAudience)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory(audience: configuredAudience);
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = Bearer(CreateToken(s_ecKey, "ES384"));

		var response = await client.GetAsync(SecureHealthEndpoints.Path, ct);
		var body = await response.Content.ReadFromJsonAsync<SecureHealthResponse>(ct);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		body.Should().BeEquivalentTo(new SecureHealthResponse(Subject, Audience));
	}

	[Fact]
	public async Task Configured_audience_replaces_the_default()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory(audience: OtherAudience);
		using var client = factory.CreateClient();

		client.DefaultRequestHeaders.Authorization = Bearer(
			CreateToken(s_ecKey, "ES384", audience: OtherAudience)
		);
		var configuredResponse = await client.GetAsync(SecureHealthEndpoints.Path, ct);
		var configuredBody = await configuredResponse.Content.ReadFromJsonAsync<SecureHealthResponse>(
			ct
		);

		client.DefaultRequestHeaders.Authorization = Bearer(CreateToken(s_ecKey, "ES384"));
		var defaultResponse = await client.GetAsync(SecureHealthEndpoints.Path, ct);

		using var scope = new AssertionScope();
		configuredResponse.StatusCode.Should().Be(HttpStatusCode.OK);
		configuredBody.Should().BeEquivalentTo(new SecureHealthResponse(Subject, OtherAudience));
		defaultResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public async Task Returns_503_when_the_oidc_url_is_not_configured(string? oidcUrl)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory(oidcUrl: oidcUrl);
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = Bearer(CreateToken(s_ecKey, "ES384"));

		var response = await client.GetAsync(SecureHealthEndpoints.Path, ct);

		response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
	}

	[Fact]
	public async Task Returns_401_without_a_token_even_when_not_configured()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory(oidcUrl: null);
		using var client = factory.CreateClient();

		var response = await client.GetAsync(SecureHealthEndpoints.Path, ct);

		response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
	}

	[Fact]
	public async Task Fetches_the_discovery_document_from_the_oidc_url_as_given()
	{
		await using var factory = new SecureHealthFactory();

		var jwt = factory
			.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
			.Get(AwsWebIdentityDefaults.AuthenticationScheme);

		using var scope = new AssertionScope();
		jwt.MetadataAddress.Should().Be(OidcUrl);
		jwt.Authority.Should().BeNull();
		jwt.TokenValidationParameters.ValidIssuer.Should().BeNull();
	}

	[Fact]
	public async Task Accepts_only_the_issuer_the_discovery_document_names()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory(documentIssuer: OtherIssuer);
		using var client = factory.CreateClient();

		client.DefaultRequestHeaders.Authorization = Bearer(
			CreateToken(s_ecKey, "ES384", issuer: OtherIssuer)
		);
		var documentIssuerResponse = await client.GetAsync(SecureHealthEndpoints.Path, ct);

		client.DefaultRequestHeaders.Authorization = Bearer(CreateToken(s_ecKey, "ES384"));
		var otherIssuerResponse = await client.GetAsync(SecureHealthEndpoints.Path, ct);

		using var scope = new AssertionScope();
		documentIssuerResponse.StatusCode.Should().Be(HttpStatusCode.OK);
		otherIssuerResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
	}

	[Theory]
	[InlineData("/health")]
	[InlineData("/health/ready")]
	public async Task Other_health_endpoints_still_answer_without_a_token(string path)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new SecureHealthFactory();
		using var client = factory.CreateClient();

		var response = await client.GetAsync(path, ct);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
	}

	[Fact]
	public async Task Live_token_from_sts_is_accepted()
	{
		// Opt-in end-to-end check against real AWS: gets a token with
		// AWSSDK.SecurityToken's GetWebIdentityToken using the ambient AWS
		// credentials, and checks it against the real issuer's signing keys.
		var oidcUrl = Environment.GetEnvironmentVariable("WEB_IDENTITY_LIVE_TEST_OIDC_URL");
		var configuredAudience = Environment.GetEnvironmentVariable(
			"WEB_IDENTITY_LIVE_TEST_AUDIENCE"
		);
		var audience = string.IsNullOrWhiteSpace(configuredAudience)
			? AwsWebIdentityDefaults.DefaultAudience
			: configuredAudience;
		Assert.SkipWhen(
			string.IsNullOrWhiteSpace(oidcUrl),
			"Set WEB_IDENTITY_LIVE_TEST_OIDC_URL (the issuer's /.well-known/openid-configuration URL), with AWS credentials, to run. WEB_IDENTITY_LIVE_TEST_AUDIENCE is optional."
		);

		var ct = TestContext.Current.CancellationToken;
		using var sts = new Amazon.SecurityToken.AmazonSecurityTokenServiceClient();
		var token = await sts.GetWebIdentityTokenAsync(
			new Amazon.SecurityToken.Model.GetWebIdentityTokenRequest
			{
				Audience = [audience],
				SigningAlgorithm = "ES384",
				DurationSeconds = 60,
			},
			ct
		);

		await using var factory = new SecureHealthFactory(
			oidcUrl: oidcUrl,
			audience: audience,
			useRealSigningKeys: true
		);
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = Bearer(token.WebIdentityToken);

		var response = await client.GetAsync(SecureHealthEndpoints.Path, ct);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
	}

	internal static AuthenticationHeaderValue Bearer(string token) => new("Bearer", token);

	internal static string CreateToken(
		SecurityKey key,
		string algorithm,
		string issuer = Issuer,
		string audience = Audience,
		string subject = Subject,
		DateTime? notBefore = null,
		DateTime? expires = null
	)
	{
		var now = DateTime.UtcNow;
		return new JsonWebTokenHandler().CreateToken(
			new SecurityTokenDescriptor
			{
				Issuer = issuer,
				Audience = audience,
				Subject = new ClaimsIdentity([new Claim("sub", subject)]),
				IssuedAt = notBefore ?? now.AddMinutes(-1),
				NotBefore = notBefore ?? now.AddMinutes(-1),
				Expires = expires ?? now.AddMinutes(5),
				SigningCredentials = new SigningCredentials(key, algorithm),
			}
		);
	}

	private static string CreateInvalidToken(string kind)
	{
		var now = DateTime.UtcNow;
		return kind switch
		{
			"wrong-audience" => CreateToken(s_ecKey, "ES384", audience: "another-service"),
			"audience-with-trailing-slash" => CreateToken(s_ecKey, "ES384", audience: Audience + "/"),
			"audience-in-another-case" => CreateToken(
				s_ecKey,
				"ES384",
				audience: Audience.ToUpperInvariant()
			),
			"wrong-issuer" => CreateToken(
				s_ecKey,
				"ES384",
				issuer: "https://other-account.tokens.sts.global.api.aws"
			),
			"expired" => CreateToken(
				s_ecKey,
				"ES384",
				notBefore: now.AddMinutes(-10),
				expires: now.AddMinutes(-5)
			),
			"not-yet-valid" => CreateToken(
				s_ecKey,
				"ES384",
				notBefore: now.AddMinutes(5),
				expires: now.AddMinutes(10)
			),
			"unknown-signing-key" => CreateToken(s_unknownKey, "ES384"),
			"tampered-payload" => Splice(
				CreateToken(s_ecKey, "ES384"),
				CreateToken(s_ecKey, "ES384", subject: "arn:aws:iam::123456789012:role/admin")
			),
			"hs256" => CreateToken(
				new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)) { KeyId = "ec-key" },
				SecurityAlgorithms.HmacSha256
			),
			"unsigned" => UnsignedToken(),
			"no-expiry" => NoExpiryToken(),
			"garbage" => "not-a-jwt",
			_ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
		};
	}

	// Keeps the signed header and signature of one token but swaps in the
	// payload of another, so the signature no longer matches.
	private static string Splice(string signed, string other)
	{
		var signedParts = signed.Split('.');
		var otherParts = other.Split('.');
		return $"{signedParts[0]}.{otherParts[1]}.{signedParts[2]}";
	}

	private static string UnsignedToken()
	{
		var now = DateTimeOffset.UtcNow;
		var header = Base64UrlEncoder.Encode("""{"alg":"none","typ":"JWT"}""");
		var payload = Base64UrlEncoder.Encode(
			$$"""{"iss":"{{Issuer}}","aud":"{{Audience}}","sub":"{{Subject}}","iat":{{now.AddMinutes(-1).ToUnixTimeSeconds()}},"exp":{{now.AddMinutes(5).ToUnixTimeSeconds()}}}"""
		);
		return $"{header}.{payload}.";
	}

	private static string NoExpiryToken()
	{
		var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
		return handler.CreateToken(
			new SecurityTokenDescriptor
			{
				Issuer = Issuer,
				Audience = Audience,
				Subject = new ClaimsIdentity([new Claim("sub", Subject)]),
				SigningCredentials = new SigningCredentials(s_ecKey, "ES384"),
			}
		);
	}

	private sealed class UnreachableConfigurationManager
		: IConfigurationManager<OpenIdConnectConfiguration>
	{
		public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel) =>
			throw new InvalidOperationException(
				"IDX20803: Unable to obtain configuration from the issuer."
			);

		public void RequestRefresh() { }
	}

	internal sealed class SecureHealthFactory(
		string? oidcUrl = OidcUrl,
		string documentIssuer = Issuer,
		string? audience = null,
		IConfigurationManager<OpenIdConnectConfiguration>? configurationManager = null,
		bool useRealSigningKeys = false,
		bool oidcUrlFromEnvironment = false
	) : WebApplicationFactory<Program>
	{
		protected override void ConfigureWebHost(IWebHostBuilder builder)
		{
			builder.ConfigureAppConfiguration(
				(_, config) =>
				{
					var settings = new Dictionary<string, string?>
					{
						[$"{AwsWebIdentityDefaults.SectionName}:Audience"] = audience,
					};
					// Left out, the value comes from the process environment.
					if (!oidcUrlFromEnvironment)
					{
						settings[AwsWebIdentityDefaults.OidcUrlVariable] = oidcUrl;
					}

					config.AddInMemoryCollection(settings);
				}
			);

			builder.ConfigureServices(services =>
			{
				services.UseCaseModuleConfigs();
				services.RemoveAll<IMongoDbClientFactory>();
				services.AddSingleton(HealthyMongo());

				if (useRealSigningKeys)
				{
					return;
				}

				// Serve the test keys in place of the issuer's JWKS, so no
				// request leaves the process.
				var manager =
					configurationManager
					?? new StaticConfigurationManager<OpenIdConnectConfiguration>(
						SigningKeys(documentIssuer)
					);
				services.PostConfigure<JwtBearerOptions>(
					AwsWebIdentityDefaults.AuthenticationScheme,
					options => options.ConfigurationManager = manager
				);
			});
		}

		private static OpenIdConnectConfiguration SigningKeys(string issuer)
		{
			var configuration = new OpenIdConnectConfiguration { Issuer = issuer };
			configuration.SigningKeys.Add(s_ecKey);
			configuration.SigningKeys.Add(s_rsaKey);
			return configuration;
		}

		private static IMongoDbClientFactory HealthyMongo()
		{
			var mongoFactory = Substitute.For<IMongoDbClientFactory>();
			var client = Substitute.For<IMongoClient>();
			var db = Substitute.For<IMongoDatabase>();
			client.GetDatabase("admin", Arg.Any<MongoDatabaseSettings?>()).Returns(db);
			db.RunCommandAsync(
					Arg.Any<Command<BsonDocument>>(),
					Arg.Any<ReadPreference>(),
					Arg.Any<CancellationToken>()
				)
				.Returns(new BsonDocument("ok", 1));
			mongoFactory.GetClient().Returns(client);
			return mongoFactory;
		}
	}
}

/// <summary>
/// Reads <c>CDP_JWT_OIDC_URL</c> from the real process environment, as CDP
/// supplies it, so runs in the env-var-mutation collection.
/// </summary>
[Collection(EnvVarMutationCollection.Name)]
public class SecureHealthEndpointEnvironmentTests
{
	[Theory]
	[InlineData("   ")]
	[InlineData("    ")]
	public async Task Returns_503_when_CDP_JWT_OIDC_URL_in_the_environment_is_only_whitespace(
		string oidcUrl
	)
	{
		var ct = TestContext.Current.CancellationToken;
		var previous = Environment.GetEnvironmentVariable(AwsWebIdentityDefaults.OidcUrlVariable);
		try
		{
			Environment.SetEnvironmentVariable(AwsWebIdentityDefaults.OidcUrlVariable, oidcUrl);

			await using var factory = new SecureHealthEndpointTests.SecureHealthFactory(
				oidcUrlFromEnvironment: true
			);
			using var client = factory.CreateClient();
			client.DefaultRequestHeaders.Authorization = SecureHealthEndpointTests.Bearer(
				SecureHealthEndpointTests.CreateToken(SecureHealthEndpointTests.EcKey, "ES384")
			);

			var response = await client.GetAsync(SecureHealthEndpoints.Path, ct);
			var options = factory
				.Services.GetRequiredService<IOptions<AwsWebIdentityOptions>>()
				.Value;

			using var scope = new AssertionScope();
			// Trimmed when bound, so whitespace is stored as empty.
			options.OidcUrl.Should().BeEmpty();
			options.IsConfigured.Should().BeFalse();
			response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
		}
		finally
		{
			Environment.SetEnvironmentVariable(AwsWebIdentityDefaults.OidcUrlVariable, previous);
		}
	}
}
