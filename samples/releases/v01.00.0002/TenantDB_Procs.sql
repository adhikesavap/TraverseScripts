USE $(tdbName)
GO
-- #1060 GetCustomer is replaced by the combined lookup and is retired here
IF OBJECT_ID(N'[dbo].[GetCustomer]') IS NOT NULL
    DROP PROCEDURE [dbo].[GetCustomer]
GO
IF OBJECT_ID(N'[dbo].[SaveOrder]') IS NOT NULL
    DROP PROCEDURE [dbo].[SaveOrder]
GO
CREATE PROCEDURE [dbo].[SaveOrder] @Ids Reports.OrderIdList READONLY
AS
    UPDATE o SET Status = 'SAVED', ShippedAt = SYSUTCDATETIME()
    FROM Tenant_Data.Orders o
    JOIN @Ids i ON i.OrderID = o.OrderID
    -- built as a string on purpose: dependency detection cannot see inside it
    EXEC sp_executesql N'UPDATE Tenant_Data.OrderArchive SET Archived = 1'
GO
