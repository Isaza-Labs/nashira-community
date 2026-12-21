using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using nashira_backend.Configuration;

namespace nashira_backend.Services.Auth;

// How the API authenticates a bearer and which role policies its routes name: one definition, used by Program.cs and by
// the hosted tests that drive a request through the same pipeline (a token a run mints for its self-API calls is read
// exactly as the API reads it).
public static class ApiAuthentication
{
    public static TokenValidationParameters TokenValidation(JwtOptions jwt) => new()
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwt.Issuer,
        ValidAudience = jwt.Audience,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.Key)),
        ClockSkew = TimeSpan.FromSeconds(30),
    };

    public static void Policies(AuthorizationOptions options)
    {
        options.AddPolicy("Admin", p => p.RequireRole("admin"));
        options.AddPolicy("Operator", p => p.RequireRole("admin", "operator"));
        options.AddPolicy("Viewer", p => p.RequireAuthenticatedUser());
        options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    }
}
