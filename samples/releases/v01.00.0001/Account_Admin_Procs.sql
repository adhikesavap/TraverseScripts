USE Account_Admin
GO
IF OBJECT_ID(N'[dbo].[GetUser]') IS NOT NULL
    DROP PROCEDURE [dbo].[GetUser]
GO
CREATE PROCEDURE [dbo].[GetUser] @UserID int
AS
    SELECT UserID, LoginName, 1 AS Active FROM dbo.Users WHERE UserID = @UserID
GO
