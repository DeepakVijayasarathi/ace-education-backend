namespace iucs.ace.domain.Enums
{
    /// <summary>
    /// Platform roles. Academic Coordinator and Management are Sub Admin permission presets,
    /// not separate roles. Each enrolled student has their own login, created when admission
    /// approves their enrollment form — there is no separate parent/guardian account.
    /// </summary>
    public enum UserRole
    {
        Admin,
        SubAdmin,
        AdmissionTeam,
        Teacher,
        Student
    }
}
