USE $(tdbName)
GO
-- Release stamp: the runner reads MAX(PatchNumber) from this table to decide where to resume.
INSERT INTO [Tenant_Data].[SchemaChangeLog]
([VersionNumber],[ReleaseNumber],[PatchNumber],[ScriptName],[ScriptDesc],[AppliedBy],[AppliedDate])
VALUES ('01','00','0001','0001_release','order totals and lines','sample',GETUTCDATE())
GO
