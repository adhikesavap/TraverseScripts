USE SharedDB
GO
IF OBJECT_ID(N'[Shared].[Lookups]', N'U') IS NULL
CREATE TABLE [Shared].[Lookups] (LookupID int PRIMARY KEY, Category varchar(50) NOT NULL, Label nvarchar(100) NOT NULL)
GO
