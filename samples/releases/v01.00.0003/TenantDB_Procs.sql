USE $(tdbName)
GO
-- #1077 include shipping date
IF OBJECT_ID(N'[dbo].[GetOrders]') IS NOT NULL
    DROP PROCEDURE [dbo].[GetOrders]
GO
CREATE PROCEDURE [dbo].[GetOrders] @CustomerID int
AS
    SELECT o.OrderID, o.Status, o.CreatedAt, o.TotalAmount, o.ShippedAt
    FROM Tenant_Data.Orders o
    WHERE o.CustomerID = @CustomerID
GO
