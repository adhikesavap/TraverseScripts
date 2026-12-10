USE $(tdbName)
GO
-- #1042 return the new TotalAmount column
IF OBJECT_ID(N'[dbo].[GetOrders]') IS NOT NULL
    DROP PROCEDURE [dbo].[GetOrders]
GO
CREATE PROCEDURE [dbo].[GetOrders] @CustomerID int
AS
    SELECT o.OrderID, o.Status, o.CreatedAt, o.TotalAmount
    FROM Tenant_Data.Orders o
    WHERE o.CustomerID = @CustomerID
GO
-- A table type used as a table-valued parameter
IF TYPE_ID(N'[Reports].[OrderIdList]') IS NULL
CREATE TYPE [Reports].[OrderIdList] AS TABLE (
    OrderID int NOT NULL, -- the order (not a line)
    Position smallint NOT NULL
)
GO
-- #1043 bulk save, builds a statement dynamically for the archive table
IF OBJECT_ID(N'[dbo].[SaveOrder]') IS NOT NULL
    DROP PROCEDURE [dbo].[SaveOrder]
GO
CREATE PROCEDURE [dbo].[SaveOrder] @Ids Reports.OrderIdList READONLY
AS
    DECLARE @sql nvarchar(max) = N'INSERT INTO Tenant_Data.OrderArchive SELECT * FROM Tenant_Data.Orders'
    UPDATE o SET Status = 'SAVED'
    FROM Tenant_Data.Orders o
    JOIN @Ids i ON i.OrderID = o.OrderID
    EXEC sp_executesql @sql
GO
IF OBJECT_ID(N'[dbo].[V_OpenOrders]') IS NOT NULL
    DROP VIEW [dbo].[V_OpenOrders]
GO
CREATE VIEW [dbo].[V_OpenOrders] AS
    SELECT OrderID, CustomerID FROM Tenant_Data.Orders WHERE Status = 'NEW' -- open means NEW
GO
