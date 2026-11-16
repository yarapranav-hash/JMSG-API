-- One-off: mark the records that were sent from the uploaded Excel file on 2026-11-01 at 00:13, so the Monthly tab counts them as
-- "via Excel upload" (new sends from a file are marked automatically; these 201 were sent before that existed).
-- Check first: this must show 201 rows (the other OK rows that night were sent from the preview, 00:09 - 00:12).
SELECT COUNT(*) AS rows_to_mark FROM dbo.PushLog_Monthly
WHERE PushDate = '2026-11-01' AND Status = 'OK' AND PushedOn >= '2026-11-01 00:13' AND PushedOn < '2026-11-01 00:14' AND Detail NOT LIKE '%(from file)';

-- Then run this (only if the count above is 201):
-- UPDATE dbo.PushLog_Monthly SET Detail = Detail + ' (from file)'
-- WHERE PushDate = '2026-11-01' AND Status = 'OK' AND PushedOn >= '2026-11-01 00:13' AND PushedOn < '2026-11-01 00:14' AND Detail NOT LIKE '%(from file)';
