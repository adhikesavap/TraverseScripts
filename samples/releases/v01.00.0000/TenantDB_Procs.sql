USE $(tdbName)
GO
-- #1001 first version of the order lookups
IF OBJECT_ID(N'[dbo].[GetOrders]') IS NOT NULL
    DROP PROCEDURE [dbo].[GetOrders]
GO
CREATE PROCEDURE [dbo].[GetOrders] @CustomerID int
AS
    SELECT o.OrderID, o.Status, o.CreatedAt
    FROM Tenant_Data.Orders o
    WHERE o.CustomerID = @CustomerID
GO
IF OBJECT_ID(N'[dbo].[GetCustomer]') IS NOT NULL
    DROP PROCEDURE [dbo].[GetCustomer]
GO
CREATE PROCEDURE [dbo].[GetCustomer] @CustomerID int
AS
    SELECT CustomerID, Name, Email FROM Tenant_Data.Customers WHERE CustomerID = @CustomerID
GO
IF OBJECT_ID(N'[dbo].[GetAllLookups]') IS NOT NULL
    DROP PROCEDURE [dbo].[GetAllLookups]
GO
CREATE PROCEDURE [dbo].[GetAllLookups]
AS
    SELECT 'tenant' AS Scope
GO
