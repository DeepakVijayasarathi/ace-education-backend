namespace iucs.ace.application.Common
{
    public static class AgeInYears
    {
        /// <summary>Whole years today (Indian date), or null when the date of birth is missing or in the future.</summary>
        public static int? From(DateOnly? dateOfBirth)
        {
            var today = IstTime.Today;
            if (dateOfBirth is not { } dob || dob > today)
            {
                return null;
            }

            var age = today.Year - dob.Year;
            return today < dob.AddYears(age) ? age - 1 : age;
        }
    }
}
