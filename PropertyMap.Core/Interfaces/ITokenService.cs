using System.Security.Claims;
using PropertyMap.Core.Entities;

namespace PropertyMap.Core.Interfaces;

public interface ITokenService
{
    string GenerateAccessToken(ApplicationUser user, IList<string> roles);
    string GenerateRefreshToken();
    ClaimsPrincipal? ValidateExpiredToken(string token);

    /// <summary>Hash (SHA-256, hex) con el que se guarda el refresh token en la base. Nunca se guarda en claro.</summary>
    string HashRefreshToken(string refreshToken);

    /// <summary>Compara en tiempo constante un refresh token recibido contra el hash guardado.</summary>
    bool RefreshTokenMatches(string? storedHash, string? presentedToken);
}
