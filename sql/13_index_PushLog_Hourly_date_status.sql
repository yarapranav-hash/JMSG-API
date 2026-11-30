-- Speeds up the two counts in the Hourly: Automatic tab ("different meters sent today" / "failed today"):
--   SELECT COUNT(DISTINCT ServiceNo) FROM dbo.PushLog_Hourly WHERE ReadingDate = @d AND Status = 'OK' / 'FAILED'
-- The existing index UQ_PushLog_Hourly (ReadingDate, ReadingHour, ServiceNo) does not hold Status, so the database had to go back to the
-- table for every row of the day (about 147,000) and timed out while a send was writing. This index holds all three, so the count reads
-- only the index. No rows are changed or deleted.
--
-- Run it yourself at a quiet time: NOT between HH:00 and HH:08 (the scheduler sends then) and not while a send is running.
-- On a table of about 4 million rows it takes a few minutes; on Standard edition it may pause writes to PushLog_Hourly meanwhile.
-- Run it in the JMSGPILOT database (sqlcmd ... -d JMSGPILOT -I -i this file).

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.PushLog_Hourly') AND name = 'IX_PushLog_Hourly_Date_Status')
    CREATE NONCLUSTERED INDEX IX_PushLog_Hourly_Date_Status ON dbo.PushLog_Hourly (ReadingDate, Status) INCLUDE (ServiceNo);

SELECT name, type_desc FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.PushLog_Hourly') AND name = 'IX_PushLog_Hourly_Date_Status';

-- to remove it again:
-- DROP INDEX IX_PushLog_Hourly_Date_Status ON dbo.PushLog_Hourly;
