USE Account_Admin
GO
IF OBJECT_ID(N'[dbo].[GetUser]') IS NOT NULL
    DROP PROCEDURE [dbo].[GetUser]
GO
CREATE PROCEDURE [dbo].[GetUser] @UserID int
AS
    SELECT UserID, LoginName FROM dbo.Users WHERE UserID = @UserID
GO
IF OBJECT_ID(N'[dbo].[GetAllLookups]') IS NOT NULL
    DROP PROCEDURE [dbo].[GetAllLookups]
GO
CREATE PROCEDURE [dbo].[GetAllLookups]
AS
    SELECT 'account' AS Scope
GO
