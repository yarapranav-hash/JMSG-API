-- Switch the vendor API address (setMonthly and setHourly use the same ENDPOINT) to the new host.
-- Only the address changes: same operations, same fields, same SOAPAction. Note https (port 80 resets the connection).
-- Run it yourself, then restart the web app (stop, dotnet build -c Release, start-web.bat) and test with one meter.

-- before
SELECT ParamName, SourceValue FROM dbo.PushConfig WHERE Operation = 'GLOBAL' AND ParamName = 'ENDPOINT';

UPDATE dbo.PushConfig
SET SourceValue = N'https://wss.tgsouthernpower.org/tsspd/services/MeterReadingService.MeterReadingServiceHttpSoap11Endpoint/'
WHERE Operation = 'GLOBAL' AND ParamName = 'ENDPOINT';

-- after
SELECT ParamName, SourceValue FROM dbo.PushConfig WHERE Operation = 'GLOBAL' AND ParamName = 'ENDPOINT';

-- to go back to the old address:
-- UPDATE dbo.PushConfig SET SourceValue = N'http://117.239.151.73:9999/tsspd/services/MeterReadingService.MeterReadingServiceHttpSoap11Endpoint/'
-- WHERE Operation = 'GLOBAL' AND ParamName = 'ENDPOINT';
