using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Helper;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace iucs.ace.application.Services
{
    /// <summary>Tells a teacher that a demo still ahead is no longer theirs. Best effort: the change is already saved.</summary>
    internal static class DemoTeacherNotice
    {
        public static async Task LostAsync(
            IUnitOfWork unitOfWork, INotificationService notifications, ILogger? logger,
            Guid teacherProfileId, string childName, DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken)
        {
            if (endUtc <= DateTime.UtcNow) return;
            try
            {
                var teacher = await unitOfWork.Repository<TeacherProfile>().Query().Include(t => t.User)
                    .FirstOrDefaultAsync(t => t.Id == teacherProfileId, cancellationToken);
                if (teacher is null) return;
                await notifications.SendTemplatedEmailAsync(
                    teacher.User.Id, teacher.User.Email, NotificationType.BookingConfirmation, "demo-teacher-unassigned",
                    new Dictionary<string, string>
                    {
                        ["ChildName"] = childName,
                        ["StartAtLocal"] = DateTimeDisplay.ToLocal(startUtc, teacher.User.TimeZoneId),
                        ["EndAtLocal"] = DateTimeDisplay.ToLocal(endUtc, teacher.User.TimeZoneId),
                    },
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogError(ex, "Teacher {TeacherProfileId} could not be told about a demo that is no longer theirs", teacherProfileId);
            }
        }
    }
}
