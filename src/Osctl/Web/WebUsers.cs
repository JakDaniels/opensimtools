// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using System.Text;
using Osctl.Ini;
using Osctl.Settings;

namespace Osctl.Web;

/// <summary>A web interface user. Every user is an admin for now; a role may come later (PLAN.md phase 7).</summary>
public sealed record WebUser(string Name, string PasswordHash, DateTimeOffset? Changed)
{
    /// <summary>
    /// A short fingerprint of the password hash, kept in each session: when the password changes (or the user is
    /// removed) it no longer matches, so every session made with the old one ends.
    /// </summary>
    public string Fingerprint => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(PasswordHash)))[..16];
}

/// <summary>
/// The web interface's users, in /etc/osctl/web-users.ini (mode 0640, group opensim: the service reads it):
/// <code>
/// [User admin]
///     PasswordHash = pbkdf2-sha256$210000$salt$hash
///     Changed = 2026-12-11T21:00:00Z
/// </code>
/// Passwords are PBKDF2-SHA256 hashes, as in SpatialAudioServer.
/// </summary>
public sealed class WebUsers(OsctlPaths paths)
{
    public const string DefaultUser = "admin";
    private const string Prefix = "User ";
    private const int Iterations = 210_000;
    private const string Scheme = "pbkdf2-sha256";

    public string File => paths.WebUsersFile;

    public IReadOnlyList<WebUser> All()
    {
        if (!System.IO.File.Exists(File))
            return [];
        return [.. IniParser.ParseFile(File).Sections
            .Where(s => s.Name.StartsWith(Prefix, StringComparison.Ordinal) && s["PasswordHash"] is { Length: > 0 })
            .Select(s => new WebUser(s.Name[Prefix.Length..].Trim(), s["PasswordHash"]!,
                DateTimeOffset.TryParse(s["Changed"], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var changed) ? changed : null))];
    }

    public WebUser? Find(string name) => All().FirstOrDefault(u => u.Name == name);

    /// <summary>The user, if the password is theirs. Takes as long for an unknown user as for a known one.</summary>
    public WebUser? Verify(string name, string password)
    {
        var user = Find(name);
        var ok = VerifyHash(password, user?.PasswordHash ?? DummyHash);
        return ok && user is not null ? user : null;
    }

    public void SetPassword(string name, string password, DateTimeOffset now)
    {
        CheckName(name);
        if (password.Length < 8)
            throw new OsctlException("The password must be at least 8 characters");
        var created = !System.IO.File.Exists(File);
        if (created)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            using var _ = new FileStream(File, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
            });
        }
        if (created || new FileInfo(File).Length == 0)
            System.IO.File.WriteAllText(File,
                "; The web interface's users ('osctl web set-password', 'osctl web remove-user'). Password hashes only.\n");
        IniFileEditor.SetValue(File, Prefix + name, "PasswordHash", Hash(password));
        IniFileEditor.SetValue(File, Prefix + name, "Changed", now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));
    }

    public bool Remove(string name)
    {
        if (Find(name) is null)
            return false;
        IniFileEditor.RemoveSection(File, Prefix + name);
        return true;
    }

    public static void CheckName(string name)
    {
        if (name.Length is 0 or > 64 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') || name[0] == '-')
            throw new OsctlException($"'{name}' is not a valid user name (letters, digits, '.', '_' and '-')");
    }

    public static string Hash(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"{Scheme}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyHash(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != Scheme || !int.TryParse(parts[1], out var iterations) || iterations < 1)
            return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static readonly string DummyHash = Hash(Guid.NewGuid().ToString());
}
