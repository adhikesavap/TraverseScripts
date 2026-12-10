USE SharedDB
GO
IF OBJECT_ID(N'[dbo].[GetAllLookups]') IS NOT NULL
    DROP PROCEDURE [dbo].[GetAllLookups]
GO
CREATE PROCEDURE [dbo].[GetAllLookups]
AS
    SELECT LookupID, Category, Label FROM Shared.Lookups
GO
