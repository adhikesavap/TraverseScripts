CREATE PROCEDURE [Reports].[GetMonthlySales] @Month date
AS
    SELECT SUM(TotalAmount) AS Total FROM Tenant_Data.Orders WHERE CreatedAt >= @Month
GO
