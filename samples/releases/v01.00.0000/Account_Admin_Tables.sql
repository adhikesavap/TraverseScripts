USE Account_Admin
GO
IF OBJECT_ID(N'[dbo].[SchemaChangeLog]', N'U') IS NULL
CREATE TABLE [dbo].[SchemaChangeLog] (PatchNumber varchar(4) NOT NULL, AppliedDate datetime2 NOT NULL)
GO
IF OBJECT_ID(N'[dbo].[Users]', N'U') IS NULL
CREATE TABLE [dbo].[Users] (UserID int IDENTITY(1,1) PRIMARY KEY, LoginName nvarchar(100) NOT NULL)
GO
