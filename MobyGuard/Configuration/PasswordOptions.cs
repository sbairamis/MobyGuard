using System.ComponentModel.DataAnnotations;

namespace MobyGuard.Configuration;

public class PasswordOptions
{
    /// <summary>
    /// Secret mixed into every stored password hash, so that a copy of the database alone is not enough to guess
    /// passwords. Optional. Once set it must stay the same: without it no stored password can be checked.
    /// </summary>
    [RegularExpression(".{32,}", ErrorMessage = "PasswordOptions:Pepper must have at least 32 characters. Generate one with 'openssl rand -hex 32'.")]
    public string? Pepper { get; init; }
}
