using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PropertyMap.Core.DTOs.Auth;
using PropertyMap.Core.DTOs.Plans;
using PropertyMap.Core.DTOs.Properties;
using PropertyMap.Core.Entities;
using PropertyMap.Core.Enums;
using PropertyMap.Infrastructure.Data;
using Xunit;

namespace PropertyMap.Tests.Api;

/// <summary>Regresiones de los agujeros cerrados en el endurecimiento de seguridad (nov-2026).</summary>
public class SecurityHardeningTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public SecurityHardeningTests(TestWebApplicationFactory factory) => _factory = factory;

    private static RegistrarRequest Registro(string email) =>
        new(email, "Ana", "García", "Test123!", "Test123!");

    // ── 1. Registro exige el código de email confirmado ──────────────────────

    [Fact]
    public async Task Registrar_SinConfirmarCodigo_Returns400()
    {
        var client = _factory.CreateClient();
        var email = $"sincodigo_{Guid.NewGuid()}@test.com";

        var resp = await client.PostAsJsonAsync("/api/auth/registrar", Registro(email));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.Null(await um.FindByEmailAsync(email));
    }

    [Fact]
    public async Task Registrar_ConCodigoPedidoPeroNoConfirmado_Returns400()
    {
        var client = _factory.CreateClient();
        var email = $"pedido_{Guid.NewGuid()}@test.com";
        await client.PostAsJsonAsync("/api/auth/pre-registro", new PreRegistroRequest(email));

        var resp = await client.PostAsJsonAsync("/api/auth/registrar", Registro(email));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task FlujoCompleto_PreRegistroConfirmarRegistrar_CreaCuentaUnaSolaVez()
    {
        var client = _factory.CreateClient();
        var email = $"flujo_{Guid.NewGuid()}@test.com";

        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync("/api/auth/pre-registro", new PreRegistroRequest(email))).StatusCode);
        var codigo = NoOpEmailService.UltimoCodigo[email];
        Assert.Matches("^[0-9]{6}$", codigo);

        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync("/api/auth/confirmar-pre-registro",
                new ConfirmarPreRegistroRequest(email, codigo))).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync("/api/auth/registrar", Registro(email))).StatusCode);

        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "Test123!"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        // La verificación se consume: no sirve para una segunda cuenta.
        using (var scope = _factory.Services.CreateScope())
        {
            var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            await um.DeleteAsync((await um.FindByEmailAsync(email))!);
        }
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("/api/auth/registrar", Registro(email))).StatusCode);
    }

    // ── 4. Códigos: límite de intentos ───────────────────────────────────────

    [Fact]
    public async Task ConfirmarCodigo_TrasCincoFallos_InvalidaElCodigo()
    {
        var client = _factory.CreateClient();
        var email = $"fuerzabruta_{Guid.NewGuid()}@test.com";
        await client.PostAsJsonAsync("/api/auth/pre-registro", new PreRegistroRequest(email));
        var codigo = NoOpEmailService.UltimoCodigo[email];
        var incorrecto = codigo == "000000" ? "111111" : "000000";

        for (var i = 0; i < 5; i++)
        {
            var fail = await client.PostAsJsonAsync("/api/auth/confirmar-pre-registro",
                new ConfirmarPreRegistroRequest(email, incorrecto));
            Assert.Equal(HttpStatusCode.BadRequest, fail.StatusCode);
        }

        var conCorrecto = await client.PostAsJsonAsync("/api/auth/confirmar-pre-registro",
            new ConfirmarPreRegistroRequest(email, codigo));
        Assert.Equal(HttpStatusCode.BadRequest, conCorrecto.StatusCode);
    }

    [Fact]
    public async Task CambiarContrasena_TrasCincoFallos_InvalidaElCodigo()
    {
        var client = _factory.CreateClient();
        var email = $"recup_{Guid.NewGuid()}@test.com";
        await TestAuthHelper.CreateVerifiedUserAsync(_factory, email, "Test123!");
        await client.PostAsJsonAsync("/api/auth/solicitar-recuperacion", new SolicitarRecuperacionRequest(email));
        var codigo = NoOpEmailService.UltimoCodigo[email];
        var incorrecto = codigo == "000000" ? "111111" : "000000";

        for (var i = 0; i < 5; i++)
            await client.PostAsJsonAsync("/api/auth/cambiar-contrasena",
                new CambiarContrasenaRequest(email, incorrecto, "Nueva123!"));

        var resp = await client.PostAsJsonAsync("/api/auth/cambiar-contrasena",
            new CambiarContrasenaRequest(email, codigo, "Nueva123!"));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Login_NueveFallos_NoBloqueaLaCuenta()
    {
        var client = _factory.CreateClient();
        var email = $"nolock_{Guid.NewGuid()}@test.com";
        await TestAuthHelper.CreateVerifiedUserAsync(_factory, email, "Test123!");

        for (var i = 0; i < 9; i++)
            await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "Mala1234!"));

        var ok = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "Test123!"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    // ── 5. Refresh tokens hasheados y rotados ────────────────────────────────

    [Fact]
    public async Task RefreshToken_SeGuardaHasheado_YRotaAlUsarse()
    {
        var client = _factory.CreateClient();
        var email = $"refresh_{Guid.NewGuid()}@test.com";
        await TestAuthHelper.CreateVerifiedUserAsync(_factory, email, "Test123!");

        var auth = await (await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "Test123!")))
            .Content.ReadFromJsonAsync<AuthResponse>();

        using (var scope = _factory.Services.CreateScope())
        {
            var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await um.FindByEmailAsync(email);
            Assert.NotEqual(auth!.RefreshToken, user!.RefreshToken);
        }

        var refreshed = await client.PostAsJsonAsync("/api/auth/refresh",
            new RefreshTokenRequest(auth!.AccessToken, auth.RefreshToken));
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);

        // El refresh token viejo ya no sirve.
        var reuse = await client.PostAsJsonAsync("/api/auth/refresh",
            new RefreshTokenRequest(auth.AccessToken, auth.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);
    }

    // ── 2. Planes pagos no se activan sin pago ───────────────────────────────

    [Fact]
    public async Task Subscribe_PlanPago_Returns402_YNoActiva()
    {
        var (client, _) = await TestAuthHelper.CreateAuthenticatedUserAsync(_factory);
        var plans = await (await client.GetAsync("/api/plans")).Content.ReadFromJsonAsync<List<PlanDto>>();
        var premium = plans!.First(p => p.Slug == "premium");

        var resp = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest(premium.Id));

        Assert.Equal(HttpStatusCode.PaymentRequired, resp.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/subscriptions/mine")).StatusCode);
    }

    [Fact]
    public async Task AdminAssignSubscription_PlanPago_Activa()
    {
        var (userClient, userId) = await TestAuthHelper.CreateAuthenticatedUserAsync(_factory);
        var (adminClient, _) = await TestAuthHelper.CreateAuthenticatedAdminAsync(_factory);
        var plans = await (await userClient.GetAsync("/api/plans")).Content.ReadFromJsonAsync<List<PlanDto>>();
        var premium = plans!.First(p => p.Slug == "premium");

        var resp = await adminClient.PutAsJsonAsync($"/api/admin/users/{userId}/subscription", new SubscribeRequest(premium.Id));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var mine = await (await userClient.GetAsync("/api/subscriptions/mine")).Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.Equal(premium.Id, mine!.PlanId);
    }

    [Fact]
    public async Task AdminAssignSubscription_NoAdmin_Returns403()
    {
        var (userClient, userId) = await TestAuthHelper.CreateAuthenticatedUserAsync(_factory);
        var resp = await userClient.PutAsJsonAsync($"/api/admin/users/{userId}/subscription", new SubscribeRequest(1));
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    // ── 3. Publicaciones nuevas pasan por moderación ─────────────────────────

    [Fact]
    public async Task CreateListing_QuedaPendienteDeAprobacion_YNoEsPublica()
    {
        var (client, _) = await TestAuthHelper.CreateAuthenticatedPublisherAsync(_factory);
        await TestAuthHelper.CreatePublisherProfileAsync(client);

        var created = await client.PostAsJsonAsync("/api/properties", SampleListing());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<IdResponse>())!.Id;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var listing = await db.PropertyListings.AsNoTracking().FirstAsync(l => l.Id == id);
            Assert.Equal(EstadoPublicacion.PendienteAprobacion, listing.Estado);
        }

        var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/api/properties/{id}")).StatusCode);
    }

    // ── 5. Imágenes validadas por contenido ──────────────────────────────────

    [Fact]
    public async Task UploadImages_ExtensionJpgPeroNoEsImagen_Rechaza()
    {
        var (client, _) = await TestAuthHelper.CreateAuthenticatedPublisherAsync(_factory);
        await TestAuthHelper.CreatePublisherProfileAsync(client);
        var created = await client.PostAsJsonAsync("/api/properties", SampleListing());
        var id = (await created.Content.ReadFromJsonAsync<IdResponse>())!.Id;

        using var form = new MultipartFormDataContent();
        var fake = new ByteArrayContent("<html><script>alert(1)</script></html>"u8.ToArray());
        fake.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        form.Add(fake, "files", "foto.jpg");

        var resp = await client.PostAsync($"/api/properties/{id}/images", form);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    private record IdResponse(int Id);

    private static CreateListingRequest SampleListing() => new(
        Operacion: TipoOperacion.Venta,
        TipoPropiedad: TipoPropiedad.Casa,
        Titulo: "Casa moderación",
        Descripcion: "Descripción de prueba",
        Precio: 100000,
        Moneda: "USD",
        DireccionTexto: "Calle Test 123",
        Ciudad: "Santa Rosa",
        Provincia: "La Pampa",
        Lat: -36.6301,
        Lng: -64.2901,
        Superficie: 100,
        SuperficieCubierta: 80,
        Ambientes: 3,
        Dormitorios: 2,
        Banos: 1,
        Antiguedad: 5,
        Cochera: true,
        Amenities: ["Balcón"]
    );
}
