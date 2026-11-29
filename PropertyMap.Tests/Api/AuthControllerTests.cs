using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using PropertyMap.Core.DTOs.Auth;
using PropertyMap.Core.Entities;
using PropertyMap.Core.Enums;
using Xunit;

namespace PropertyMap.Tests.Api;

public class AuthControllerTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly HttpClient _client;
    private readonly TestWebApplicationFactory _factory;

    public AuthControllerTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task LegacyRegister_IsGone_Returns404()
    {
        var request = new RegisterRequest("Juan", "Pérez", $"test_{Guid.NewGuid()}@example.com", "Test123!", "Test123!");
        var response = await _client.PostAsJsonAsync("/api/auth/register", request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task LegacyVerifyEmail_IsGone_Returns404()
    {
        var response = await _client.PostAsJsonAsync("/api/auth/verify-email",
            new VerifyEmailRequest("x@example.com", "000000"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Login_UnverifiedEmail_Returns401()
    {
        var email = $"unverified_{Guid.NewGuid()}@example.com";
        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            await userManager.CreateAsync(new ApplicationUser
            {
                UserName = email, Email = email, Nombre = "A", Apellido = "B",
                EmailConfirmed = false, Estado = EstadoUsuario.PendienteVerificacion
            }, "Test123!");
        }
        var response = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "Test123!"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Login_VerifiedUser_ReturnsTokens()
    {
        var email = $"verified_{Guid.NewGuid()}@example.com";
        await TestAuthHelper.CreateVerifiedUserAsync(_factory, email, "Test123!", "Ana", "García");

        var response = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "Test123!"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotEmpty(auth!.AccessToken);
        Assert.NotEmpty(auth.RefreshToken);
        Assert.Contains("User", auth.Roles);
    }

    [Fact]
    public async Task SolicitarRecuperacion_UnknownEmail_Returns200WithSafeMessage()
    {
        var response = await _client.PostAsJsonAsync("/api/auth/solicitar-recuperacion",
            new SolicitarRecuperacionRequest("nobody@example.com"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<MessageResponse>();
        Assert.Contains("Si el email está registrado", body!.Message);
    }

    [Fact]
    public async Task GetListings_ReturnsOk()
    {
        var response = await _client.GetAsync("/api/listings");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

public record MessageResponse(string Message);
