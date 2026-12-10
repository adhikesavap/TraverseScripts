USE $(tdbName)
GO
IF OBJECT_ID(N'[Tenant_Data].[SchemaChangeLog]', N'U') IS NULL
CREATE TABLE [Tenant_Data].[SchemaChangeLog] (
    VersionNumber varchar(2)   NOT NULL,
    ReleaseNumber varchar(2)   NOT NULL,
    PatchNumber   varchar(4)   NOT NULL,
    ScriptName    varchar(100) NOT NULL,
    ScriptDesc    varchar(500) NULL,
    AppliedBy     varchar(100) NULL,
    AppliedDate   datetime2    NOT NULL
)
GO
IF OBJECT_ID(N'[Tenant_Data].[Customers]', N'U') IS NULL
CREATE TABLE [Tenant_Data].[Customers] (
    CustomerID int IDENTITY(1,1) NOT NULL PRIMARY KEY, -- surrogate key (generated)
    Name       nvarchar(200) NOT NULL,
    Email      nvarchar(255) NULL
)
GO
IF OBJECT_ID(N'[Tenant_Data].[Orders]', N'U') IS NULL
CREATE TABLE [Tenant_Data].[Orders] (
    OrderID    int IDENTITY(1,1) NOT NULL PRIMARY KEY,
    CustomerID int NOT NULL,
    Status     varchar(20) NOT NULL DEFAULT ('NEW'),
    CreatedAt  datetime2 NOT NULL DEFAULT (SYSUTCDATETIME())
)
GO
