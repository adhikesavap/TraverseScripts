USE $(tdbName)
GO
IF COL_LENGTH('Tenant_Data.Customers', 'Phone') IS NULL
    ALTER TABLE [Tenant_Data].[Customers] ADD Phone nvarchar(30) NULL
GO
