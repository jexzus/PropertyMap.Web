using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using PropertyMap.Core.DTOs.Auth;
using PropertyMap.Core.Entities;
using PropertyMap.Core.Enums;
using PropertyMap.Core.Interfaces;
using PropertyMap.Infrastructure.Data;

namespace PropertyMap.Api.Controllers;

[ApiController]
[Route("api/auth")]
[EnableRateLimiting("auth")]
public class AuthController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ITokenService _tokenService;
    private readonly IEmailService _emailService;
    private readonly IConfiguration _config;
    private readonly AppDbContext _db;
    private readonly IPublisherRepository _publishers;

    public AuthController(
        UserManager<ApplicationUser> userManager,
        ITokenService tokenService,
        IEmailService emailService,
        IConfiguration config,
        AppDbContext db,
        IPublisherRepository publishers)
    {
        _userManager = userManager;
        _tokenService = tokenService;
        _emailService = emailService;
        _config = config;
        _db = db;
        _publishers = publishers;
    }

    // El flujo legacy (POST register / verify-email) se eliminó: permitía crear cuentas
    // saltando el registro en 3 pasos y su código de 6 dígitos no tenía límite de intentos.

    private const string TipoRegistro = "registro";
    private const string TipoRecuperacion = "recuperacion";
    private const int MaxIntentosPorCodigo = 5;
    private const int MaxCodigosPorHora = 5;
    private static readonly TimeSpan VidaCodigo = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan VentanaRegistro = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan EsperaReenvio = TimeSpan.FromSeconds(30);

    // ── Registro en 3 pasos: pre-registro → confirmar código → registrar ──────

    [HttpPost("pre-registro")]
    public async Task<IActionResult> PreRegistro(PreRegistroRequest request)
    {
        var email = NormalizarEmail(request.Email);
        if (email is null)
            return BadRequest(new { message = "El email es requerido." });

        if (await _userManager.FindByEmailAsync(email) != null)
            return Conflict(new { message = "El email ya está registrado." });

        var (codigo, error) = await EmitirCodigoAsync(email, TipoRegistro);
        if (codigo is null)
            return BadRequest(new { message = error });

        await _emailService.SendEmailVerificationAsync(email, "", codigo);

        return Ok(new { message = "Código enviado al email." });
    }

    [HttpPost("confirmar-pre-registro")]
    public async Task<IActionResult> ConfirmarPreRegistro(ConfirmarPreRegistroRequest request)
    {
        var email = NormalizarEmail(request.Email);
        var token = email is null ? null : await ValidarCodigoAsync(email, TipoRegistro, request.Codigo);
        if (token == null)
            return BadRequest(new { message = "Código inválido o expirado." });

        // No se marca como usado: queda "verificado" y lo consume POST registrar.
        token.VerificadoAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        return Ok(new { message = "Código verificado. Podés completar el registro." });
    }

    [HttpPost("registrar")]
    public async Task<IActionResult> Registrar(RegistrarRequest request)
    {
        var email = NormalizarEmail(request.Email);
        if (email is null)
            return BadRequest(new { message = "El email es requerido." });

        if (string.IsNullOrWhiteSpace(request.Nombre) || request.Nombre.Length > 100 ||
            (request.Apellido?.Length ?? 0) > 100)
            return BadRequest(new { message = "Nombre o apellido inválidos." });

        if (request.Password != request.ConfirmPassword)
            return BadRequest(new { message = "Las contraseñas no coinciden." });

        var ahora = DateTime.UtcNow;
        var verificadoDesde = ahora - VentanaRegistro;
        var verificacion = await _db.PreRegistroTokens
            .Where(t => t.Email == email && t.Tipo == TipoRegistro && !t.Usado &&
                        t.VerificadoAt != null && t.VerificadoAt > verificadoDesde)
            .OrderByDescending(t => t.VerificadoAt)
            .FirstOrDefaultAsync();
        if (verificacion == null)
            return BadRequest(new { message = "Primero verificá tu email con el código que te enviamos." });

        if (await _userManager.FindByEmailAsync(email) != null)
            return Conflict(new { message = "El email ya está registrado." });

        var user = new ApplicationUser
        {
            Nombre = request.Nombre.Trim(),
            Apellido = request.Apellido?.Trim() ?? "",
            Email = email,
            UserName = email,
            EmailConfirmed = true,
            Estado = EstadoUsuario.Activo,
            FechaRegistro = ahora
        };

        var result = await _userManager.CreateAsync(user, request.Password);
        if (!result.Succeeded)
            return BadRequest(new { errors = result.Errors.Select(e => e.Description) });

        verificacion.Usado = true;
        await _db.SaveChangesAsync();

        await _userManager.AddToRoleAsync(user, "User");
        await _userManager.AddToRoleAsync(user, "Publisher");

        await _publishers.AddAsync(new Publisher
        {
            UserId = user.Id,
            Nombre = $"{user.Nombre} {user.Apellido}".Trim(),
            Email = email,
            Telefono = "",
            Tipo = TipoPublicador.Particular
        });

        await _emailService.SendWelcomeAsync(email, user.Nombre);

        return Ok(new { message = "Cuenta creada exitosamente." });
    }

    // ── Recuperar contraseña en 2 pasos ───────────────────────────────────────

    [HttpPost("solicitar-recuperacion")]
    public async Task<IActionResult> SolicitarRecuperacion(SolicitarRecuperacionRequest request)
    {
        const string safeMsg = "Si el email está registrado, recibirás un código en breve.";

        var email = NormalizarEmail(request.Email);
        if (email is null)
            return Ok(new { message = safeMsg });

        var user = await _userManager.FindByEmailAsync(email);
        if (user == null || !user.EmailConfirmed)
            return Ok(new { message = safeMsg });

        var (codigo, _) = await EmitirCodigoAsync(email, TipoRecuperacion);
        // Si está limitado no lo decimos: la respuesta es idéntica exista o no la cuenta.
        if (codigo is not null)
            await _emailService.SendCodigoRecuperacionAsync(email, user.Nombre, codigo);

        return Ok(new { message = safeMsg });
    }

    [HttpPost("cambiar-contrasena")]
    public async Task<IActionResult> CambiarContrasena(CambiarContrasenaRequest request)
    {
        var email = NormalizarEmail(request.Email);
        var token = email is null ? null : await ValidarCodigoAsync(email, TipoRecuperacion, request.Codigo);
        if (token == null)
            return BadRequest(new { message = "Código inválido o expirado." });

        var user = await _userManager.FindByEmailAsync(email!);
        if (user == null)
            return BadRequest(new { message = "Código inválido o expirado." });

        var resetToken = await _userManager.GeneratePasswordResetTokenAsync(user);
        var result = await _userManager.ResetPasswordAsync(user, resetToken, request.NuevaContrasena);
        if (!result.Succeeded)
            return BadRequest(new { errors = result.Errors.Select(e => e.Description) });

        token.Usado = true;
        await _db.SaveChangesAsync();

        // Cambiar la contraseña cierra las sesiones abiertas y levanta un bloqueo por intentos.
        user.RefreshToken = null;
        user.RefreshTokenExpiry = null;
        await _userManager.UpdateAsync(user);
        await _userManager.SetLockoutEndDateAsync(user, null);
        await _userManager.ResetAccessFailedCountAsync(user);

        return Ok(new { message = "Contraseña actualizada correctamente." });
    }

    // ── Login / Refresh ───────────────────────────────────────────────────────

    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginRequest request)
    {
        var user = await _userManager.FindByEmailAsync(request.Email);
        if (user == null)
            return Unauthorized(new { message = "Credenciales incorrectas." });

        if (await _userManager.IsLockedOutAsync(user))
            return StatusCode(423, new { message = "Cuenta bloqueada temporalmente por intentos fallidos. Probá de nuevo en unos minutos." });

        if (!await _userManager.CheckPasswordAsync(user, request.Password))
        {
            await _userManager.AccessFailedAsync(user);
            return Unauthorized(new { message = "Credenciales incorrectas." });
        }

        await _userManager.ResetAccessFailedCountAsync(user);

        if (!user.EmailConfirmed)
            return Unauthorized(new { message = "Debés verificar tu email antes de iniciar sesión." });

        if (user.Estado == EstadoUsuario.Suspendido)
            return Unauthorized(new { message = "Tu cuenta está suspendida." });

        return Ok(await EmitirSesionAsync(user));
    }

    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(RefreshTokenRequest request)
    {
        var principal = _tokenService.ValidateExpiredToken(request.AccessToken);
        if (principal == null)
            return Unauthorized(new { message = "Token inválido." });

        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var user = userId is null ? null : await _userManager.FindByIdAsync(userId);
        if (user == null ||
            !_tokenService.RefreshTokenMatches(user.RefreshToken, request.RefreshToken) ||
            user.RefreshTokenExpiry < DateTime.UtcNow)
            return Unauthorized(new { message = "Refresh token inválido o expirado." });

        if (user.Estado == EstadoUsuario.Suspendido || await _userManager.IsLockedOutAsync(user))
        {
            user.RefreshToken = null;
            user.RefreshTokenExpiry = null;
            await _userManager.UpdateAsync(user);
            return Unauthorized(new { message = "Refresh token inválido o expirado." });
        }

        return Ok(await EmitirSesionAsync(user));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Rota el refresh token (se guarda solo su hash) y arma la respuesta de sesión.</summary>
    private async Task<AuthResponse> EmitirSesionAsync(ApplicationUser user)
    {
        var roles = await _userManager.GetRolesAsync(user);
        var jwtSettings = _config.GetSection("JwtSettings");

        var refreshToken = _tokenService.GenerateRefreshToken();
        user.RefreshToken = _tokenService.HashRefreshToken(refreshToken);
        user.RefreshTokenExpiry = DateTime.UtcNow.AddDays(
            int.Parse(jwtSettings["RefreshTokenExpiryDays"] ?? "7"));
        await _userManager.UpdateAsync(user);

        return new AuthResponse(
            AccessToken: _tokenService.GenerateAccessToken(user, roles),
            RefreshToken: refreshToken,
            AccessTokenExpiry: DateTime.UtcNow.AddMinutes(
                int.Parse(jwtSettings["AccessTokenExpiryMinutes"] ?? "15")),
            UserId: user.Id,
            Email: user.Email!,
            NombreCompleto: $"{user.Nombre} {user.Apellido}",
            Roles: roles
        );
    }

    private static string? NormalizarEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var e = email.Trim().ToLowerInvariant();
        return e.Length > 256 ? null : e;
    }

    /// <summary>
    /// Crea un código nuevo e invalida los anteriores del mismo tipo, así nunca hay más de
    /// un código vivo por email (si no, los intentos se repartirían entre varios códigos).
    /// </summary>
    private async Task<(string? Codigo, string? Error)> EmitirCodigoAsync(string email, string tipo)
    {
        var ahora = DateTime.UtcNow;
        var haceUnaHora = ahora.AddHours(-1);
        var recientes = await _db.PreRegistroTokens
            .Where(t => t.Email == email && t.Tipo == tipo && t.CreatedAt > haceUnaHora)
            .Select(t => t.CreatedAt)
            .ToListAsync();

        if (recientes.Any(c => c > ahora - EsperaReenvio))
            return (null, "Esperá unos segundos antes de reenviar el código.");
        if (recientes.Count >= MaxCodigosPorHora)
            return (null, "Pediste demasiados códigos. Probá de nuevo en una hora.");

        var vivos = await _db.PreRegistroTokens
            .Where(t => t.Email == email && t.Tipo == tipo && !t.Usado)
            .ToListAsync();
        foreach (var t in vivos) t.Usado = true;

        var codigo = GenerateCode();
        _db.PreRegistroTokens.Add(new PreRegistroToken
        {
            Email = email,
            TokenHash = HashCode(codigo),
            ExpiresAt = ahora + VidaCodigo,
            Usado = false,
            CreatedAt = ahora,
            Tipo = tipo
        });
        await _db.SaveChangesAsync();
        return (codigo, null);
    }

    /// <summary>
    /// Devuelve el código vivo si coincide. Cada fallo suma un intento; al llegar a
    /// <see cref="MaxIntentosPorCodigo"/> el código queda invalidado y hay que pedir otro.
    /// </summary>
    private async Task<PreRegistroToken?> ValidarCodigoAsync(string email, string tipo, string? codigo)
    {
        var token = await _db.PreRegistroTokens
            .Where(t => t.Email == email && t.Tipo == tipo && !t.Usado && t.VerificadoAt == null)
            .OrderByDescending(t => t.CreatedAt)
            .FirstOrDefaultAsync();

        if (token == null || token.ExpiresAt < DateTime.UtcNow)
            return null;

        var ok = !string.IsNullOrEmpty(codigo) &&
                 CryptographicOperations.FixedTimeEquals(
                     Encoding.ASCII.GetBytes(HashCode(codigo.Trim())),
                     Encoding.ASCII.GetBytes(token.TokenHash));
        if (ok) return token;

        token.Intentos++;
        if (token.Intentos >= MaxIntentosPorCodigo)
            token.Usado = true;
        await _db.SaveChangesAsync();
        return null;
    }

    private static string GenerateCode() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static string HashCode(string code)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(code));
        return Convert.ToHexString(bytes);
    }
}
