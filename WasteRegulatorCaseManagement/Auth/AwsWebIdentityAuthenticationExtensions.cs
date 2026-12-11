using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace WasteRegulatorCaseManagement.Auth;

public static class AwsWebIdentityAuthenticationExtensions
{
	/// <summary>
	/// Adds the <see cref="AwsWebIdentityDefaults.AuthenticationScheme"/>
	/// scheme, which checks bearer tokens issued by AWS STS
	/// <c>GetWebIdentityToken</c>. STS has no API to verify these tokens:
	/// they are standard signed JWTs, verified against the keys at the
	/// issuer's JWKS endpoint, found through the OpenID discovery document
	/// that <c>CDP_JWT_OIDC_URL</c> names. The issuer is taken from that
	/// document too.
	/// </summary>
	public static AuthenticationBuilder AddAwsWebIdentity(this AuthenticationBuilder builder)
	{
		var services = builder.Services;

		// Bound lazily so test fixtures that add config via
		// WebApplicationFactory.ConfigureAppConfiguration can still override it.
		services
			.AddOptions<AwsWebIdentityOptions>()
			.Configure<IConfiguration>(
				(options, config) =>
				{
					config.GetSection(AwsWebIdentityDefaults.SectionName).Bind(options);
					options.OidcUrl = config[AwsWebIdentityDefaults.OidcUrlVariable]?.Trim();
				}
			)
			// The binder copies an empty value (WebIdentityAuth__Audience=)
			// over the default; treat it as not set.
			.PostConfigure(options =>
			{
				if (string.IsNullOrWhiteSpace(options.Audience))
				{
					options.Audience = AwsWebIdentityDefaults.DefaultAudience;
				}
			});

		services.AddSingleton<AwsWebIdentityEvents>();

		services
			.AddOptions<JwtBearerOptions>(AwsWebIdentityDefaults.AuthenticationScheme)
			.Configure<IOptions<AwsWebIdentityOptions>>(
				(jwt, webIdentity) => ConfigureJwtBearer(jwt, webIdentity.Value)
			);

		return builder.AddJwtBearer(AwsWebIdentityDefaults.AuthenticationScheme, _ => { });
	}

	private static void ConfigureJwtBearer(JwtBearerOptions jwt, AwsWebIdentityOptions webIdentity)
	{
		jwt.EventsType = typeof(AwsWebIdentityEvents);
		jwt.MapInboundClaims = false;
		jwt.RequireHttpsMetadata = true;

		if (webIdentity.IsConfigured)
		{
			jwt.MetadataAddress = webIdentity.OidcUrl!;
		}

		// No ValidIssuer: with none set, the only issuer accepted is the
		// one the discovery document names.
		jwt.TokenValidationParameters = new TokenValidationParameters
		{
			ValidAudience = webIdentity.Audience,
			ValidateIssuer = true,
			ValidateAudience = true,
			// Otherwise the audience followed by "/" would also pass.
			IgnoreTrailingSlashWhenValidatingAudience = false,
			ValidateLifetime = true,
			RequireExpirationTime = true,
			RequireSignedTokens = true,
			ValidAlgorithms = AwsWebIdentityDefaults.SigningAlgorithms,
			ClockSkew = AwsWebIdentityDefaults.ClockSkew,
			NameClaimType = "sub",
		};
	}
}
