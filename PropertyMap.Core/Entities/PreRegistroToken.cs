namespace PropertyMap.Core.Entities;

public class PreRegistroToken
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public bool Usado { get; set; }
    public DateTime CreatedAt { get; set; }
    public string Tipo { get; set; } = ""; // "registro" | "recuperacion"

    /// <summary>Intentos fallidos contra este código. Al llegar al máximo el código se invalida.</summary>
    public int Intentos { get; set; }

    /// <summary>
    /// Momento en que el usuario demostró que el código era correcto (solo "registro").
    /// POST /api/auth/registrar exige un token verificado y no usado para ese email.
    /// </summary>
    public DateTime? VerificadoAt { get; set; }
}
