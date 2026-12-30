using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Users;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public interface IStaffAttendanceService
    {
        Task<IReadOnlyList<StaffAttendanceDayRowDto>> GetDayAsync(DateOnly date, CancellationToken cancellationToken = default);
        Task SaveDayAsync(Guid markerUserId, SaveStaffAttendanceRequest request, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<StaffAttendanceSummaryRowDto>> GetSummaryAsync(int year, int month, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<MyAttendanceDayDto>> GetMineAsync(Guid userId, int year, int month, CancellationToken cancellationToken = default);
    }

    public class StaffAttendanceService : IStaffAttendanceService
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly IAuditLogService _auditLog;

        public StaffAttendanceService(IUnitOfWork unitOfWork, IAuditLogService auditLog)
        {
            _unitOfWork = unitOfWork;
            _auditLog = auditLog;
        }

        public async Task<IReadOnlyList<StaffAttendanceDayRowDto>> GetDayAsync(DateOnly date, CancellationToken cancellationToken = default)
        {
            var staff = await StaffAsync(cancellationToken);
            var marks = await _unitOfWork.Repository<StaffAttendance>().Query()
                .Where(a => a.Date == date)
                .ToDictionaryAsync(a => a.UserId, cancellationToken);
            return staff.Select(u =>
            {
                marks.TryGetValue(u.Id, out var mark);
                return new StaffAttendanceDayRowDto
                {
                    UserId = u.Id,
                    Name = u.Name,
                    Role = u.Role,
                    Status = mark?.Status,
                    Note = mark?.Note,
                };
            }).ToList();
        }

        public async Task SaveDayAsync(Guid markerUserId, SaveStaffAttendanceRequest request, CancellationToken cancellationToken = default)
        {
            // India is ahead of UTC, so "today" is taken on the Indian calendar.
            if (request.Date > DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330)))
            {
                throw new DomainValidationException("Attendance can't be marked for a future date.");
            }

            if (request.Marks.Count == 0)
            {
                throw new DomainValidationException("Mark at least one person.");
            }

            var staffIds = (await StaffAsync(cancellationToken)).Select(s => s.Id).ToHashSet();
            if (request.Marks.Any(m => !staffIds.Contains(m.UserId) || !Enum.IsDefined(m.Status)))
            {
                throw new DomainValidationException("One of those people is not an active staff member.");
            }

            if (request.Marks.Any(m => m.UserId == markerUserId))
            {
                var isAdmin = await _unitOfWork.Repository<User>()
                    .ExistsAsync(u => u.Id == markerUserId && u.Role == UserRole.Admin, cancellationToken);
                if (!isAdmin)
                {
                    throw new ForbiddenException("Someone else has to mark your own attendance.");
                }
            }

            var ids = request.Marks.Select(m => m.UserId).Distinct().ToList();
            var existing = await _unitOfWork.Repository<StaffAttendance>().TrackedQuery()
                .Where(a => a.Date == request.Date && ids.Contains(a.UserId))
                .ToDictionaryAsync(a => a.UserId, cancellationToken);

            foreach (var mark in request.Marks.GroupBy(m => m.UserId).Select(g => g.Last()))
            {
                var note = string.IsNullOrWhiteSpace(mark.Note) ? null : mark.Note.Trim();
                if (existing.TryGetValue(mark.UserId, out var row))
                {
                    if (row.Status == mark.Status && row.Note == note)
                    {
                        continue;
                    }

                    row.Status = mark.Status;
                    row.Note = note;
                }
                else
                {
                    row = new StaffAttendance { UserId = mark.UserId, Date = request.Date, Status = mark.Status, Note = note };
                    await _unitOfWork.Repository<StaffAttendance>().AddAsync(row, cancellationToken);
                }

                await _auditLog.StageAsync(AuditAction.Update, nameof(StaffAttendance), row.Id.ToString(),
                    changesJson: $"{{\"date\":\"{request.Date:yyyy-MM-dd}\",\"status\":\"{mark.Status}\"}}",
                    cancellationToken: cancellationToken);
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<StaffAttendanceSummaryRowDto>> GetSummaryAsync(
            int year, int month, CancellationToken cancellationToken = default)
        {
            var (first, last) = Month(year, month);
            var staff = await StaffAsync(cancellationToken);
            var marks = await _unitOfWork.Repository<StaffAttendance>().Query()
                .Where(a => a.Date >= first && a.Date <= last)
                .ToListAsync(cancellationToken);
            var byUser = marks.ToLookup(a => a.UserId);
            return staff.Select(u => new StaffAttendanceSummaryRowDto
            {
                UserId = u.Id,
                Name = u.Name,
                Role = u.Role,
                Present = byUser[u.Id].Count(a => a.Status == StaffAttendanceStatus.Present),
                Absent = byUser[u.Id].Count(a => a.Status == StaffAttendanceStatus.Absent),
                HalfDay = byUser[u.Id].Count(a => a.Status == StaffAttendanceStatus.HalfDay),
                Leave = byUser[u.Id].Count(a => a.Status == StaffAttendanceStatus.Leave),
            }).ToList();
        }

        public async Task<IReadOnlyList<MyAttendanceDayDto>> GetMineAsync(
            Guid userId, int year, int month, CancellationToken cancellationToken = default)
        {
            var (first, last) = Month(year, month);
            return await _unitOfWork.Repository<StaffAttendance>().Query()
                .Where(a => a.UserId == userId && a.Date >= first && a.Date <= last)
                .OrderBy(a => a.Date)
                .Select(a => new MyAttendanceDayDto { Date = a.Date, Status = a.Status, Note = a.Note })
                .ToListAsync(cancellationToken);
        }

        private static (DateOnly First, DateOnly Last) Month(int year, int month)
        {
            if (year is < 2000 or > 2100 || month is < 1 or > 12)
            {
                throw new DomainValidationException("Pick a valid month.");
            }

            var first = new DateOnly(year, month, 1);
            return (first, first.AddMonths(1).AddDays(-1));
        }

        private async Task<List<(Guid Id, string Name, string Role)>> StaffAsync(CancellationToken cancellationToken)
        {
            var users = await _unitOfWork.Repository<User>().Query()
                .Where(u => u.Status == UserStatus.Active
                            && (u.Role == UserRole.Teacher || u.Role == UserRole.SubAdmin || u.Role == UserRole.AdmissionTeam))
                .OrderBy(u => u.FirstName).ThenBy(u => u.LastName)
                .Select(u => new { u.Id, u.FirstName, u.LastName, u.Role })
                .ToListAsync(cancellationToken);
            return users.Select(u => (u.Id, $"{u.FirstName} {u.LastName}".Trim(), u.Role.ToString())).ToList();
        }
    }
}
