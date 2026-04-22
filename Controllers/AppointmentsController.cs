using System.Data;
using APBD7_REST_API.DTOs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace APBD7_REST_API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AppointmentsController : ControllerBase
{
    private static readonly HashSet<string> AllowedStatuses = new(StringComparer.Ordinal)
    {
        "Scheduled",
        "Completed",
        "Cancelled"
    };

    private readonly IConfiguration _configuration;

    public AppointmentsController(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    private string GetConnectionString()
    {
        return _configuration.GetConnectionString("DefaultConnection")
               ?? throw new InvalidOperationException("Connection string 'DefaultConnection' was not found.");
    }

    [HttpGet]
    [ProducesResponseType(typeof(IEnumerable<AppointmentListDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAppointments(
        [FromQuery] string? status,
        [FromQuery] string? patientLastName,
        [FromQuery] int? idDoctor)
    {
        if (!string.IsNullOrWhiteSpace(status) && !AllowedStatuses.Contains(status))
        {
            return BadRequest(new ErrorResponseDto
            {
                Message = "Status must be one of: Scheduled, Completed, Cancelled."
            });
        }

        if (idDoctor.HasValue && idDoctor.Value <= 0)
        {
            return BadRequest(new ErrorResponseDto
            {
                Message = "idDoctor must be greater than 0."
            });
        }

        var appointments = new List<AppointmentListDto>();

        await using var connection = new SqlConnection(GetConnectionString());
        await connection.OpenAsync();

        const string sql = @"
SELECT
    a.IdAppointment,
    a.AppointmentDate,
    a.Status,
    a.Reason,
    p.FirstName + N' ' + p.LastName AS PatientFullName,
    p.Email AS PatientEmail
FROM dbo.Appointments a
JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
WHERE (@Status IS NULL OR a.Status = @Status)
  AND (@PatientLastName IS NULL OR p.LastName = @PatientLastName)
  AND (@IdDoctor IS NULL OR a.IdDoctor = @IdDoctor)
ORDER BY a.AppointmentDate;";

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value =
            string.IsNullOrWhiteSpace(status) ? (object)DBNull.Value : status;
        command.Parameters.Add("@PatientLastName", SqlDbType.NVarChar, 80).Value =
            string.IsNullOrWhiteSpace(patientLastName) ? (object)DBNull.Value : patientLastName;
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value =
            idDoctor.HasValue ? idDoctor.Value : (object)DBNull.Value;

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            appointments.Add(new AppointmentListDto
            {
                IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
                AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
                Status = reader.GetString(reader.GetOrdinal("Status")),
                Reason = reader.GetString(reader.GetOrdinal("Reason")),
                PatientFullName = reader.GetString(reader.GetOrdinal("PatientFullName")),
                PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail"))
            });
        }

        return Ok(appointments);
    }

    [HttpGet("{idAppointment:int}")]
    [ProducesResponseType(typeof(AppointmentDetailsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAppointmentById(int idAppointment)
    {
        if (idAppointment <= 0)
        {
            return BadRequest(new ErrorResponseDto { Message = "idAppointment must be greater than 0." });
        }

        await using var connection = new SqlConnection(GetConnectionString());
        await connection.OpenAsync();

        var dto = await GetAppointmentDetailsByIdInternalAsync(connection, idAppointment);
        if (dto is null)
        {
            return NotFound(new ErrorResponseDto
            {
                Message = $"Appointment with id {idAppointment} was not found."
            });
        }

        return Ok(dto);
    }

    [HttpPost]
    [ProducesResponseType(typeof(AppointmentDetailsDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateAppointment([FromBody] CreateAppointmentRequestDto request)
    {
        var validationError = ValidateCreateRequest(request);
        if (validationError is not null)
        {
            return BadRequest(new ErrorResponseDto { Message = validationError });
        }

        await using var connection = new SqlConnection(GetConnectionString());
        await connection.OpenAsync();

        if (!await PatientExistsAndActiveAsync(connection, request.IdPatient))
        {
            return BadRequest(new ErrorResponseDto { Message = "Patient does not exist or is inactive." });
        }

        if (!await DoctorExistsAndActiveAsync(connection, request.IdDoctor))
        {
            return BadRequest(new ErrorResponseDto { Message = "Doctor does not exist or is inactive." });
        }

        if (await DoctorHasConflictAsync(connection, request.IdDoctor, request.AppointmentDate, null))
        {
            return Conflict(new ErrorResponseDto { Message = "Doctor already has an appointment at this time." });
        }

        const string insertSql = @"
INSERT INTO dbo.Appointments
    (IdPatient, IdDoctor, AppointmentDate, Status, Reason)
OUTPUT INSERTED.IdAppointment
VALUES
    (@IdPatient, @IdDoctor, @AppointmentDate, @Status, @Reason);";

        await using var command = new SqlCommand(insertSql, connection);
        command.Parameters.Add("@IdPatient", SqlDbType.Int).Value = request.IdPatient;
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = request.IdDoctor;
        command.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = request.AppointmentDate;
        command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value = "Scheduled";
        command.Parameters.Add("@Reason", SqlDbType.NVarChar, 250).Value = request.Reason.Trim();

        var insertedId = Convert.ToInt32(await command.ExecuteScalarAsync());
        var createdAppointment = await GetAppointmentDetailsByIdInternalAsync(connection, insertedId);

        return CreatedAtAction(nameof(GetAppointmentById), new { idAppointment = insertedId }, createdAppointment);
    }

    [HttpPut("{idAppointment:int}")]
    [ProducesResponseType(typeof(AppointmentDetailsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateAppointment(int idAppointment, [FromBody] UpdateAppointmentRequestDto request)
    {
        if (idAppointment <= 0)
        {
            return BadRequest(new ErrorResponseDto { Message = "idAppointment must be greater than 0." });
        }

        var validationError = ValidateUpdateRequest(request);
        if (validationError is not null)
        {
            return BadRequest(new ErrorResponseDto { Message = validationError });
        }

        await using var connection = new SqlConnection(GetConnectionString());
        await connection.OpenAsync();

        var existingAppointment = await GetAppointmentHeaderAsync(connection, idAppointment);
        if (existingAppointment is null)
        {
            return NotFound(new ErrorResponseDto
            {
                Message = $"Appointment with id {idAppointment} was not found."
            });
        }

        if (!await PatientExistsAndActiveAsync(connection, request.IdPatient))
        {
            return BadRequest(new ErrorResponseDto { Message = "Patient does not exist or is inactive." });
        }

        if (!await DoctorExistsAndActiveAsync(connection, request.IdDoctor))
        {
            return BadRequest(new ErrorResponseDto { Message = "Doctor does not exist or is inactive." });
        }

        if (existingAppointment.Status == "Completed" && existingAppointment.AppointmentDate != request.AppointmentDate)
        {
            return Conflict(new ErrorResponseDto
            {
                Message = "Completed appointment date cannot be changed."
            });
        }

        var timeOrDoctorChanged = existingAppointment.AppointmentDate != request.AppointmentDate
                                  || existingAppointment.IdDoctor != request.IdDoctor;

        if (timeOrDoctorChanged && await DoctorHasConflictAsync(connection, request.IdDoctor, request.AppointmentDate, idAppointment))
        {
            return Conflict(new ErrorResponseDto { Message = "Doctor already has another appointment at this time." });
        }

        const string updateSql = @"
UPDATE dbo.Appointments
SET IdPatient = @IdPatient,
    IdDoctor = @IdDoctor,
    AppointmentDate = @AppointmentDate,
    Status = @Status,
    Reason = @Reason,
    InternalNotes = @InternalNotes
WHERE IdAppointment = @IdAppointment;";

        await using var command = new SqlCommand(updateSql, connection);
        command.Parameters.Add("@IdPatient", SqlDbType.Int).Value = request.IdPatient;
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = request.IdDoctor;
        command.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = request.AppointmentDate;
        command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value = request.Status;
        command.Parameters.Add("@Reason", SqlDbType.NVarChar, 250).Value = request.Reason.Trim();
        command.Parameters.Add("@InternalNotes", SqlDbType.NVarChar, 500).Value =
            string.IsNullOrWhiteSpace(request.InternalNotes) ? (object)DBNull.Value : request.InternalNotes.Trim();
        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await command.ExecuteNonQueryAsync();

        var updatedAppointment = await GetAppointmentDetailsByIdInternalAsync(connection, idAppointment);
        return Ok(updatedAppointment);
    }

    [HttpDelete("{idAppointment:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponseDto), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteAppointment(int idAppointment)
    {
        if (idAppointment <= 0)
        {
            return BadRequest(new ErrorResponseDto { Message = "idAppointment must be greater than 0." });
        }

        await using var connection = new SqlConnection(GetConnectionString());
        await connection.OpenAsync();

        var existingAppointment = await GetAppointmentHeaderAsync(connection, idAppointment);
        if (existingAppointment is null)
        {
            return NotFound(new ErrorResponseDto
            {
                Message = $"Appointment with id {idAppointment} was not found."
            });
        }

        if (existingAppointment.Status == "Completed")
        {
            return Conflict(new ErrorResponseDto
            {
                Message = "Completed appointment cannot be deleted."
            });
        }

        const string deleteSql = @"
DELETE FROM dbo.Appointments
WHERE IdAppointment = @IdAppointment;";

        await using var command = new SqlCommand(deleteSql, connection);
        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;
        await command.ExecuteNonQueryAsync();

        return NoContent();
    }

    private static string? ValidateCreateRequest(CreateAppointmentRequestDto request)
    {
        if (request.IdPatient <= 0)
        {
            return "IdPatient must be greater than 0.";
        }

        if (request.IdDoctor <= 0)
        {
            return "IdDoctor must be greater than 0.";
        }

        if (request.AppointmentDate <= DateTime.UtcNow)
        {
            return "Appointment date cannot be in the past.";
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return "Reason is required.";
        }

        if (request.Reason.Trim().Length > 250)
        {
            return "Reason must be at most 250 characters long.";
        }

        return null;
    }

    private static string? ValidateUpdateRequest(UpdateAppointmentRequestDto request)
    {
        if (request.IdPatient <= 0)
        {
            return "IdPatient must be greater than 0.";
        }

        if (request.IdDoctor <= 0)
        {
            return "IdDoctor must be greater than 0.";
        }

        if (request.AppointmentDate <= DateTime.UtcNow)
        {
            return "Appointment date cannot be in the past.";
        }

        if (string.IsNullOrWhiteSpace(request.Status) || !AllowedStatuses.Contains(request.Status))
        {
            return "Status must be one of: Scheduled, Completed, Cancelled.";
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return "Reason is required.";
        }

        if (request.Reason.Trim().Length > 250)
        {
            return "Reason must be at most 250 characters long.";
        }

        if (!string.IsNullOrWhiteSpace(request.InternalNotes) && request.InternalNotes.Trim().Length > 500)
        {
            return "InternalNotes must be at most 500 characters long.";
        }

        return null;
    }

    private static async Task<bool> PatientExistsAndActiveAsync(SqlConnection connection, int idPatient)
    {
        const string sql = @"
SELECT COUNT(1)
FROM dbo.Patients
WHERE IdPatient = @IdPatient
  AND IsActive = 1;";

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IdPatient", SqlDbType.Int).Value = idPatient;

        var count = Convert.ToInt32(await command.ExecuteScalarAsync());
        return count > 0;
    }

    private static async Task<bool> DoctorExistsAndActiveAsync(SqlConnection connection, int idDoctor)
    {
        const string sql = @"
SELECT COUNT(1)
FROM dbo.Doctors
WHERE IdDoctor = @IdDoctor
  AND IsActive = 1;";

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = idDoctor;

        var count = Convert.ToInt32(await command.ExecuteScalarAsync());
        return count > 0;
    }

    private static async Task<bool> DoctorHasConflictAsync(
        SqlConnection connection,
        int idDoctor,
        DateTime appointmentDate,
        int? excludedAppointmentId)
    {
        const string sql = @"
SELECT COUNT(1)
FROM dbo.Appointments
WHERE IdDoctor = @IdDoctor
  AND AppointmentDate = @AppointmentDate
  AND (@ExcludedAppointmentId IS NULL OR IdAppointment <> @ExcludedAppointmentId);";

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = idDoctor;
        command.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = appointmentDate;
        command.Parameters.Add("@ExcludedAppointmentId", SqlDbType.Int).Value =
            excludedAppointmentId.HasValue ? excludedAppointmentId.Value : (object)DBNull.Value;

        var count = Convert.ToInt32(await command.ExecuteScalarAsync());
        return count > 0;
    }

    private static async Task<AppointmentHeader?> GetAppointmentHeaderAsync(SqlConnection connection, int idAppointment)
    {
        const string sql = @"
SELECT IdAppointment, IdDoctor, AppointmentDate, Status
FROM dbo.Appointments
WHERE IdAppointment = @IdAppointment;";

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new AppointmentHeader(
            reader.GetInt32(reader.GetOrdinal("IdAppointment")),
            reader.GetInt32(reader.GetOrdinal("IdDoctor")),
            reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
            reader.GetString(reader.GetOrdinal("Status"))
        );
    }

    private static async Task<AppointmentDetailsDto?> GetAppointmentDetailsByIdInternalAsync(SqlConnection connection, int idAppointment)
    {
        const string sql = @"
SELECT
    a.IdAppointment,
    a.AppointmentDate,
    a.Status,
    a.Reason,
    a.InternalNotes,
    a.CreatedAt,
    p.IdPatient,
    p.FirstName AS PatientFirstName,
    p.LastName AS PatientLastName,
    p.Email AS PatientEmail,
    p.PhoneNumber AS PatientPhoneNumber,
    d.IdDoctor,
    d.FirstName AS DoctorFirstName,
    d.LastName AS DoctorLastName,
    d.LicenseNumber,
    s.Name AS SpecializationName
FROM dbo.Appointments a
JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
JOIN dbo.Doctors d ON d.IdDoctor = a.IdDoctor
JOIN dbo.Specializations s ON s.IdSpecialization = d.IdSpecialization
WHERE a.IdAppointment = @IdAppointment;";

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new AppointmentDetailsDto
        {
            IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
            AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
            Status = reader.GetString(reader.GetOrdinal("Status")),
            Reason = reader.GetString(reader.GetOrdinal("Reason")),
            InternalNotes = reader.IsDBNull(reader.GetOrdinal("InternalNotes"))
                ? null
                : reader.GetString(reader.GetOrdinal("InternalNotes")),
            CreatedAt = reader.GetDateTime(reader.GetOrdinal("CreatedAt")),
            IdPatient = reader.GetInt32(reader.GetOrdinal("IdPatient")),
            PatientFirstName = reader.GetString(reader.GetOrdinal("PatientFirstName")),
            PatientLastName = reader.GetString(reader.GetOrdinal("PatientLastName")),
            PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail")),
            PatientPhoneNumber = reader.GetString(reader.GetOrdinal("PatientPhoneNumber")),
            IdDoctor = reader.GetInt32(reader.GetOrdinal("IdDoctor")),
            DoctorFirstName = reader.GetString(reader.GetOrdinal("DoctorFirstName")),
            DoctorLastName = reader.GetString(reader.GetOrdinal("DoctorLastName")),
            LicenseNumber = reader.GetString(reader.GetOrdinal("LicenseNumber")),
            SpecializationName = reader.GetString(reader.GetOrdinal("SpecializationName"))
        };
    }

    private sealed record AppointmentHeader(int IdAppointment, int IdDoctor, DateTime AppointmentDate, string Status);
}
