namespace iucs.ace.application.Common.Interfaces
{
    public class StudentIdCardData
    {
        public string StudentName { get; set; } = null!;

        public string AdmissionNumber { get; set; } = null!;

        public DateOnly? DateOfBirth { get; set; }

        public string ParentName { get; set; } = null!;

        public string? ParentPhone { get; set; }

        /// <summary>JPEG or PNG bytes; the card is printed without a photo when null.</summary>
        public byte[]? Photo { get; set; }
    }

    public interface IStudentIdCardGenerator
    {
        byte[] Generate(StudentIdCardData data);
    }
}
