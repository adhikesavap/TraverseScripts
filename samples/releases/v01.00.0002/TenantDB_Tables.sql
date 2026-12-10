USE $(tdbName)
GO
IF COL_LENGTH('Tenant_Data.Orders', 'ShippedAt') IS NULL
    ALTER TABLE [Tenant_Data].[Orders] ADD ShippedAt datetime2 NULL
GO
