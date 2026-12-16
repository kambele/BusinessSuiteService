Imports System.Configuration
Imports System.Data
Imports System.Data.SqlClient

Friend NotInheritable Class ServiceRuntime
    Private Const RunLockName As String = "BusinessSuiteService.WorkflowCycle"
    Private Shared ReadOnly StatusChangeSubmittedFrom As New Date(2026, 9, 1)

    Private Sub New()
    End Sub

    Public Shared ReadOnly Property PollInterval As TimeSpan
        Get
            Return TimeSpan.FromMinutes(GetPositiveInteger("SleepInMinutes", 2))
        End Get
    End Property

    Public Shared ReadOnly Property StopWait As TimeSpan
        Get
            Return TimeSpan.FromSeconds(GetPositiveInteger("StopWaitSeconds", 30))
        End Get
    End Property

    Public Shared ReadOnly Property AutoAssignBatchSize As Integer
        Get
            Return GetPositiveInteger("AutoAssignBatchSize", 250)
        End Get
    End Property

    Public Shared ReadOnly Property StatusChangeBatchSize As Integer
        Get
            Return GetPositiveInteger("StatusChangeBatchSize", 250)
        End Get
    End Property

    Public Shared ReadOnly Property CommandTimeoutSeconds As Integer
        Get
            Return GetPositiveInteger("DatabaseCommandTimeoutSeconds", 120)
        End Get
    End Property

    Public Shared ReadOnly Property PostTimeoutMilliseconds As Integer
        Get
            Return checkedSecondsToMilliseconds(GetPositiveInteger("PostTimeoutSeconds", 60))
        End Get
    End Property

    Public Shared Function IsEnabled(key As String, Optional defaultValue As Boolean = False) As Boolean
        Dim configuredValue = ConfigurationManager.AppSettings.Get(key)
        If String.IsNullOrWhiteSpace(configuredValue) Then
            Return defaultValue
        End If

        Select Case configuredValue.Trim().ToUpperInvariant()
            Case "1", "TRUE", "YES", "ON"
                Return True
            Case "0", "FALSE", "NO", "OFF"
                Return False
            Case Else
                Return defaultValue
        End Select
    End Function

    Public Shared Function TryAcquireRunLock() As SqlConnection
        Dim connection As New SqlConnection(ConfigurationManager.AppSettings.Get("DB"))
        connection.Open()

        Using command As New SqlCommand(
            "DECLARE @result int; " &
            "EXEC @result = sys.sp_getapplock " &
            "@Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Session', " &
            "@LockTimeout = 0, @DbPrincipal = 'public'; " &
            "SELECT @result;", connection)
            command.CommandTimeout = CommandTimeoutSeconds
            command.Parameters.Add("@resource", SqlDbType.NVarChar, 255).Value = RunLockName

            Dim result = Convert.ToInt32(command.ExecuteScalar())
            If result < 0 Then
                connection.Dispose()
                Return Nothing
            End If
        End Using

        Return connection
    End Function

    Public Shared Function SynchronizeLoadingDates(connection As SqlConnection) As Integer
        Const sql As String =
";WITH first_tasks AS
(
    SELECT task_row.id,
           CASE
               WHEN UPPER(LTRIM(RTRIM(ISNULL(definition.loading_type, 'INSTANT')))) = 'AFTER DUE DATE'
                    AND process_row.form_due_date IS NOT NULL
                   THEN dbo.DateAddWorkDay(1, process_row.form_due_date)
               ELSE COALESCE(process_row.form_action_date,
                             process_row.submitted_on,
                             process_row.created_on,
                             process_row.date_created)
           END AS loading_date
    FROM dbo.tasks task_row
    INNER JOIN dbo.processes process_row ON process_row.id = task_row.process
    INNER JOIN dbo.process_definitions definition ON definition.id = process_row.process_definition
    LEFT JOIN dbo.task_definitions task_definition ON task_definition.id = task_row.task_definition
    WHERE task_row.assigned_to IS NULL
      AND task_row.completion_date IS NULL
      AND ISNULL(task_row.status, 1) = 1
      AND ISNULL(task_row.is_deleted, 0) = 0
      AND ISNULL(task_row.sort_order, task_definition.sort_order) = 1
)
UPDATE task_row
SET created_on = first_tasks.loading_date,
    date_updated = GETDATE()
FROM dbo.tasks task_row
INNER JOIN first_tasks ON first_tasks.id = task_row.id
WHERE first_tasks.loading_date IS NOT NULL
  AND (task_row.created_on IS NULL OR task_row.created_on <> first_tasks.loading_date);"

        Using command As New SqlCommand(sql, connection)
            command.CommandTimeout = CommandTimeoutSeconds
            Return command.ExecuteNonQuery()
        End Using
    End Function

    'Monitoring is optional and must never prevent the workflow from running.
    Public Shared Sub RecordWorkflowCycle(connection As SqlConnection, finished As Boolean,
                                         durationMilliseconds As Long, failedStep As String)
        Const sql As String =
"IF OBJECT_ID(N'dbo.system_workflow_heartbeat', N'U') IS NULL RETURN;
IF @finished = 0
BEGIN
    UPDATE dbo.system_workflow_heartbeat
    SET started_on = GETDATE(), cycle_status = 'Running', poll_seconds = @poll
    WHERE service_name = 'Business Suite Workflow';
    IF @@ROWCOUNT = 0
        INSERT dbo.system_workflow_heartbeat (service_name, started_on, cycle_status, poll_seconds)
        VALUES ('Business Suite Workflow', GETDATE(), 'Running', @poll);
END
ELSE
    UPDATE dbo.system_workflow_heartbeat
    SET completed_on = GETDATE(), cycle_status = CASE WHEN @step IS NULL THEN 'Completed' ELSE 'Step failed' END,
        duration_ms = @duration, last_failed_step = @step
    WHERE service_name = 'Business Suite Workflow';"
        Try
            Using command As New SqlCommand(sql, connection)
                command.CommandTimeout = 3
                command.Parameters.Add("@finished", SqlDbType.Bit).Value = finished
                command.Parameters.Add("@duration", SqlDbType.BigInt).Value = durationMilliseconds
                command.Parameters.Add("@poll", SqlDbType.Int).Value = CInt(Math.Min(86400, PollInterval.TotalSeconds))
                command.Parameters.Add("@step", SqlDbType.VarChar, 80).Value = If(failedStep Is Nothing, CType(DBNull.Value, Object), failedStep)
                command.ExecuteNonQuery()
            End Using
        Catch ex As SqlException
            'The existing application/database diagnostics remain the fallback.
        Catch ex As InvalidOperationException
            'Do not mask an interrupted workflow if the connection has closed.
        End Try
    End Sub

    Public Shared Sub RecordAutomaticAssignment(taskId As Long, userId As Long, clusterId As Long?)
        Const sql As String =
"IF OBJECT_ID(N'dbo.system_assignment_routes', N'U') IS NULL RETURN;
INSERT dbo.system_assignment_routes (task_id, assigned_on, process_id, user_id, cluster_id, route_source)
SELECT t.id, t.date_assigned, t.process, t.assigned_to, @cluster, 'Workflow service'
FROM dbo.tasks AS t
WHERE t.id = @task AND t.process IS NOT NULL AND t.is_deleted = 0 AND t.assigned_to = @user
  AND t.date_assigned BETWEEN DATEADD(minute, -5, GETDATE()) AND GETDATE()
  AND NOT EXISTS (
      SELECT 1 FROM dbo.system_assignment_routes AS e WHERE e.task_id = t.id AND e.assigned_on = t.date_assigned
  );"
        Try
            Dim settings = New SqlConnectionStringBuilder(ConfigurationManager.AppSettings.Get("DB")) With {.ConnectTimeout = 3}
            Using connection As New SqlConnection(settings.ConnectionString), command As New SqlCommand(sql, connection)
                command.CommandTimeout = 3
                command.Parameters.Add("@task", SqlDbType.BigInt).Value = taskId
                command.Parameters.Add("@user", SqlDbType.BigInt).Value = userId
                command.Parameters.Add("@cluster", SqlDbType.BigInt).Value = If(clusterId.HasValue, CType(clusterId.Value, Object), DBNull.Value)
                connection.Open()
                command.ExecuteNonQuery()
            End Using
        Catch ex As SqlException
            'Do not retry or undo a successful assignment because monitoring is unavailable.
        Catch ex As InvalidOperationException
            'An unavailable connection must not interrupt actual task routing.
        End Try
    End Sub

    Public Shared Function UpdateMissingTaskSortOrders(connection As SqlConnection) As Integer
        Const sql As String =
";WITH task_order AS
(
    SELECT task_row.id,
           task_definition.sort_order AS definition_sort_order,
           ROW_NUMBER() OVER
           (
               PARTITION BY task_row.process
               ORDER BY CASE WHEN task_definition.sort_order IS NULL THEN 1 ELSE 0 END,
                        task_definition.sort_order,
                        task_row.id
           ) AS calculated_sort_order
    FROM dbo.tasks task_row
    LEFT JOIN dbo.task_definitions task_definition ON task_definition.id = task_row.task_definition
)
UPDATE task_row
SET sort_order = COALESCE(task_order.definition_sort_order, task_order.calculated_sort_order),
    date_updated = GETDATE()
FROM dbo.tasks task_row
INNER JOIN task_order ON task_order.id = task_row.id
WHERE task_row.sort_order IS NULL;"

        Using command As New SqlCommand(sql, connection)
            command.CommandTimeout = CommandTimeoutSeconds
            Return command.ExecuteNonQuery()
        End Using
    End Function

    Public Shared Function GetEligibleTaskIds() As List(Of Long)
        Dim taskIds As New List(Of Long)()

        Using connection As New SqlConnection(ConfigurationManager.AppSettings.Get("DB"))
            connection.Open()

            Using command As New SqlCommand("dbo.GetUnassignedTaskList", connection)
                command.CommandType = CommandType.StoredProcedure
                command.CommandTimeout = CommandTimeoutSeconds
                command.Parameters.Add("@BatchSize", SqlDbType.Int).Value = AutoAssignBatchSize

                Using reader = command.ExecuteReader(CommandBehavior.SequentialAccess)
                    While reader.Read()
                        If Not reader.IsDBNull(0) Then
                            taskIds.Add(reader.GetInt64(0))
                        End If
                    End While
                End Using
            End Using
        End Using

        Return taskIds.Distinct().ToList()
    End Function

    Public Shared Function GetPendingStatusChangeProcessIds(connection As SqlConnection) As List(Of Long)
        Dim processIds As New List(Of Long)()
        Const sql As String =
"IF COL_LENGTH('dbo.processes', 'form_status_change') IS NULL
BEGIN
    SELECT CAST(NULL AS bigint) AS id WHERE 1 = 0;
    RETURN;
END;

DECLARE @now datetime = GETDATE();
DECLARE @rotationOffset bigint =
    CONVERT(bigint, DATEDIFF(minute, CONVERT(datetime, '20200101', 112), @now) / 2) * @BatchSize;

;WITH pending_processes AS
(
    SELECT process_row.id,
           COALESCE(process_row.date_updated, process_row.date_created) AS changed_on,
           ROW_NUMBER() OVER
           (
               ORDER BY COALESCE(process_row.date_updated, process_row.date_created), process_row.id
           ) AS queue_number,
           COUNT_BIG(*) OVER () AS queue_count
    FROM dbo.processes AS process_row WITH (READPAST)
    WHERE process_row.form_status_change = 1
      AND ISNULL(process_row.is_deleted, 0) = 0
      AND process_row.submitted_on >= @SubmittedFrom
)
SELECT TOP (@BatchSize) process_row.id
FROM pending_processes AS process_row
ORDER BY CASE WHEN process_row.changed_on >= DATEADD(day, -2, @now) THEN 0 ELSE 1 END,
         CASE
             WHEN process_row.changed_on >= DATEADD(day, -2, @now) THEN process_row.changed_on
         END DESC,
         CASE
             WHEN process_row.queue_count = 0 THEN 0
             ELSE
                 (
                     CONVERT(bigint, process_row.queue_number - 1)
                     - (@rotationOffset % process_row.queue_count)
                     + process_row.queue_count
                 ) % process_row.queue_count
         END,
         process_row.id;"

        Using command As New SqlCommand(sql, connection)
            command.CommandTimeout = CommandTimeoutSeconds
            command.Parameters.Add("@BatchSize", SqlDbType.Int).Value = StatusChangeBatchSize
            command.Parameters.Add("@SubmittedFrom", SqlDbType.Date).Value = StatusChangeSubmittedFrom

            Using reader = command.ExecuteReader(CommandBehavior.SequentialAccess)
                While reader.Read()
                    If Not reader.IsDBNull(0) Then
                        processIds.Add(reader.GetInt64(0))
                    End If
                End While
            End Using
        End Using

        Return processIds
    End Function

    Public Shared Function IsStatusChangePending(connection As SqlConnection, processId As Long) As Boolean
        Const sql As String =
"SELECT CASE WHEN EXISTS
(
    SELECT 1
    FROM dbo.processes
    WHERE id = @ProcessId
      AND form_status_change = 1
) THEN 1 ELSE 0 END;"

        Using command As New SqlCommand(sql, connection)
            command.CommandTimeout = CommandTimeoutSeconds
            command.Parameters.Add("@ProcessId", SqlDbType.BigInt).Value = processId
            Return Convert.ToInt32(command.ExecuteScalar()) = 1
        End Using
    End Function

    Private Shared Function GetPositiveInteger(key As String, defaultValue As Integer) As Integer
        Dim parsedValue As Integer
        If Integer.TryParse(ConfigurationManager.AppSettings.Get(key), parsedValue) AndAlso parsedValue > 0 Then
            Return parsedValue
        End If

        Return defaultValue
    End Function

    Private Shared Function checkedSecondsToMilliseconds(seconds As Integer) As Integer
        If seconds > Integer.MaxValue \ 1000 Then
            Return Integer.MaxValue
        End If

        Return seconds * 1000
    End Function
End Class
