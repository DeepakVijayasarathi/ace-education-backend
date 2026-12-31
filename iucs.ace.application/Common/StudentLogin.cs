namespace iucs.ace.application.Common
{
    /// <summary>
    /// Every enrolled student gets their own login, minted the moment admission approves their
    /// enrollment form — not an email a family picked, since siblings would then have no way to
    /// hold distinct accounts on one shared guardian address. The key lives on the same reserved
    /// <see cref="ParentLogin.NoEmailDomain"/> domain as a phone-only parent's placeholder email,
    /// so every existing email-shaped uniqueness/lookup path (User.Email) needs no schema change.
    /// </summary>
    public static class StudentLogin
    {
        /// <summary>
        /// A short, unique, never-deliverable login key such as "ace-k7h2p9@no-email.invalid".
        /// Uniqueness only needs to be practically certain, not cryptographically — the caller
        /// still owns checking the actual User.Email uniqueness constraint.
        /// </summary>
        public static string GenerateLoginKey()
        {
            var suffix = Guid.NewGuid().ToString("N")[..8];
            return $"ace-{suffix}@{ParentLogin.NoEmailDomain}";
        }

        /// <summary>What people see and type: the Student ID without its internal domain, or a real email as-is.</summary>
        public static string DisplayId(string loginKey) =>
            ParentLogin.IsPlaceholderEmail(loginKey) ? loginKey.Trim().Split('@')[0] : loginKey;

        /// <summary>The stored User.Email for what was typed at sign-in: a bare Student ID gets its domain back.</summary>
        public static string ToLoginKey(string typed)
        {
            var value = typed.Trim().ToLowerInvariant();
            return value.Length == 0 || value.Contains('@') ? value : $"{value}@{ParentLogin.NoEmailDomain}";
        }
    }
}
