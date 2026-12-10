USE $(tdbName)
GO
IF COL_LENGTH('Tenant_Data.Orders', 'TotalAmount') IS NULL
    ALTER TABLE [Tenant_Data].[Orders] ADD TotalAmount decimal(18,2) NULL -- #1042 order totals
GO
IF OBJECT_ID(N'[Tenant_Data].[OrderLines]', N'U') IS NULL
CREATE TABLE [Tenant_Data].[OrderLines] (
    OrderLineID int IDENTITY(1,1) NOT NULL PRIMARY KEY,
    OrderID     int NOT NULL,
    Sku         varchar(40) NOT NULL,
    Quantity    int NOT NULL
)
GO
