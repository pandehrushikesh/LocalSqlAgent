-- ============================================================================
-- LocalSqlAgent V1 Test Database Seed Data: SqlAgentLab
-- Includes intentional ties (salaries/prices), duplicates (cities), NULLs,
-- orphan customers (no orders), unshipped orders, and overdue/partial invoices.
-- ============================================================================

USE SqlAgentLab;
GO

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET NOCOUNT ON;

-- 1. Departments (6)
INSERT INTO dbo.Departments (DepartmentName, Location, Budget) VALUES
(N'Engineering', N'Pune',      8500000.00),
(N'Sales',       N'Mumbai',    5200000.00),
(N'Operations',  N'Bengaluru', 4100000.00),
(N'Finance',     N'Mumbai',    3200000.00),
(N'Support',     N'Hyderabad', 2600000.00),
(N'HR',          N'Pune',      1900000.00);

-- 2. Employees (18) — intentional Salary ties (180000, 140000, 95000) to test DENSE_RANK vs ROW_NUMBER
INSERT INTO dbo.Employees (FirstName, LastName, JobTitle, DepartmentId, ManagerId, HireDate, IsActive, Salary, TaxIdLast4, PersonalEmail) VALUES
(N'Aarav',   N'Mehta',    N'VP Engineering',       1, NULL, '2020-01-15', 1, 240000.00, '1042', N'aarav.m@example.local'),
(N'Priya',   N'Nair',     N'VP Sales',             2, NULL, '2020-03-01', 1, 220000.00, '2089', N'priya.n@example.local'),
(N'Rohan',   N'Kulkarni', N'Head of Operations',   3, NULL, '2020-06-10', 1, 180000.00, '3115', N'rohan.k@example.local'),
(N'Ananya',  N'Sharma',   N'Finance Controller',   4, NULL, '2021-02-01', 1, 180000.00, '4220', N'ananya.s@example.local'),
(N'Vikram',  N'Joshi',    N'Support Manager',      5, 3,    '2021-05-15', 1, 140000.00, '5331', N'vikram.j@example.local'),
(N'Sneha',   N'Patel',    N'HR Manager',           6, NULL, '2021-08-20', 1, 140000.00, '6448', N'sneha.p@example.local'),
(N'Karthik', N'Rao',      N'Staff Engineer',       1, 1,    '2021-11-01', 1, 175000.00, '7552', N'karthik.r@example.local'),
(N'Meera',   N'Desai',    N'Senior Engineer',      1, 1,    '2022-01-10', 1, 135000.00, '8663', N'meera.d@example.local'),
(N'Arjun',   N'Verma',    N'Data Engineer',        1, 1,    '2022-04-18', 1, 125000.00, '9774', N'arjun.v@example.local'),
(N'Neha',    N'Iyer',     N'Enterprise Account Exec', 2, 2, '2022-02-14', 1, 130000.00, '1885', N'neha.i@example.local'),
(N'Siddharth',N'Bansal',  N'Senior Account Exec',  2, 2,    '2022-07-01', 1, 115000.00, '2996', N'sid.b@example.local'),
(N'Kavya',   N'Menon',    N'Account Executive',    2, 2,    '2023-01-09', 1,  95000.00, '3007', N'kavya.m@example.local'),
(N'Aditya',  N'Gupta',    N'Account Executive',    2, 2,    '2023-06-12', 1,  95000.00, '4118', N'aditya.g@example.local'),
(N'Divya',   N'Reddy',    N'Ops Analyst',          3, 3,    '2023-03-01', 1,  88000.00, '5229', N'divya.r@example.local'),
(N'Nikhil',  N'Chawla',   N'Senior Accountant',    4, 4,    '2022-09-05', 1, 108000.00, '6330', N'nikhil.c@example.local'),
(N'Pooja',   N'Saxena',   N'Support Specialist',   5, 5,    '2024-01-22', 1,  72000.00, '7441', N'pooja.s@example.local'),
(N'Rahul',   N'Kapoor',   N'Former Sales Rep',     2, 2,    '2021-04-01', 0,  90000.00, '8552', N'rahul.k@example.local'),
(N'Isha',    N'Kaur',     N'Junior Engineer',      1, 7,    '2025-02-03', 1,  82000.00, '9663', N'isha.k@example.local');

-- 3. Customers (20) — duplicate cities for DISTINCT; last 3 customers intentionally have ZERO orders
INSERT INTO dbo.Customers (CustomerName, Segment, City, State, Country, SignupDate, IsActive, Email, Phone) VALUES
(N'Deccan Logistics Pvt Ltd', N'Enterprise', N'Pune',      N'Maharashtra', N'India', '2023-01-10', 1, N'procurement@deccan.example', N'9820000001'),
(N'Sahyadri Retail Co',       N'SMB',        N'Pune',      N'Maharashtra', N'India', '2023-02-14', 1, N'orders@sahyadri.example',    N'9820000002'),
(N'Indus MedTech',            N'Enterprise', N'Mumbai',    N'Maharashtra', N'India', '2023-03-01', 1, N'ap@indusmed.example',        N'9820000003'),
(N'Western Traders',          N'SMB',        N'Mumbai',    N'Maharashtra', N'India', '2023-03-22', 1, N'hello@westerntraders.example',N'9820000004'),
(N'Narmada Mart',             N'Retail',     N'Indore',    N'Madhya Pradesh', N'India', '2023-04-05', 1, N'buy@narmadamart.example', N'9820000005'),
(N'Vindhya Systems',          N'Enterprise', N'Bengaluru', N'Karnataka',   N'India', '2023-05-12', 1, N'it@vindhya.example',         N'9820000006'),
(N'Kaveri Electronics',       N'SMB',        N'Bengaluru', N'Karnataka',   N'India', '2023-06-18', 1, N'sales@kaveri.example',       N'9820000007'),
(N'Lotus Homeware',           N'Retail',     N'Hyderabad', N'Telangana',   N'India', '2023-07-07', 1, N'shop@lotus.example',         N'9820000008'),
(N'Apex Diagnostics',         N'Enterprise', N'Hyderabad', N'Telangana',   N'India', '2023-08-19', 1, N'ops@apexdx.example',         N'9820000009'),
(N'Aravalli Supplies',        N'SMB',        N'Jaipur',    N'Rajasthan',   N'India', '2023-09-25', 1, N'supply@aravalli.example',    N'9820000010'),
(N'Coastal Foods',            N'Retail',     N'Kochi',     N'Kerala',      N'India', '2023-11-02', 1, N'contact@coastal.example',    N'9820000011'),
(N'Metro Office Hub',         N'SMB',        N'Delhi',     N'Delhi',       N'India', '2024-01-11', 1, N'desk@metrohub.example',      N'9820000012'),
(N'Sunrise Wellness',         N'Retail',     N'Pune',      N'Maharashtra', N'India', '2024-02-20', 1, N'care@sunrise.example',       N'9820000013'),
(N'Delta Cloud Labs',         N'Enterprise', N'Bengaluru', N'Karnataka',   N'India', '2024-04-08', 1, N'fin@deltacloud.example',     N'9820000014'),
(N'BluePeak Apparel',         N'Retail',     N'Ahmedabad', N'Gujarat',     N'India', '2024-05-15', 1, N'store@bluepeak.example',     N'9820000015'),
(N'Verma Stationers',         N'Retail',     N'Delhi',     N'Delhi',       N'India', '2024-07-01', 1, N'info@vermastat.example',     N'9820000016'),
(N'OldTown Imports',          N'SMB',        N'Chennai',   N'Tamil Nadu',  N'India', '2023-10-10', 0, N'legacy@oldtown.example',     N'9820000017'),
-- No orders for these 3 customers (great for LEFT JOIN / NOT EXISTS queries)
(N'Orion BioLabs',            N'Enterprise', N'Chennai',   N'Tamil Nadu',  N'India', '2026-09-01', 1, N'leads@orionbio.example',     N'9820000018'),
(N'Saffron Kitchen',          N'Retail',     N'Jaipur',    N'Rajasthan',   N'India', '2026-10-12', 1, N'hi@saffron.example',         N'9820000019'),
(N'Zenith Freight',           N'SMB',        N'Mumbai',    N'Maharashtra', N'India', '2026-11-05', 1, N'ops@zenithfreight.example',  N'9820000020');

-- 4. Categories (5)
INSERT INTO dbo.Categories (CategoryName, Description) VALUES
(N'Compute',     N'Laptops, workstations, and mini PCs'),
(N'Peripherals', N'Monitors, keyboards, docks, and webcams'),
(N'Networking',  N'Routers, switches, and access points'),
(N'Storage',     N'SSDs, NAS drives, and backup appliances'),
(N'Software',    N'Annual licenses and productivity bundles');

-- 5. Products (20) — includes price ties and discontinued items
INSERT INTO dbo.Products (Sku, ProductName, CategoryId, UnitPrice, CostPrice, StockQty, IsActive, DiscontinuedDate) VALUES
(N'CMP-101', N'WorkBook Pro 14',        1, 82000.00, 62000.00, 24, 1, NULL),
(N'CMP-102', N'WorkBook Air 13',        1, 64000.00, 48000.00, 35, 1, NULL),
(N'CMP-103', N'DeskMini Ryzen 7',       1, 52000.00, 39000.00, 18, 1, NULL),
(N'CMP-104', N'TowerStation X',         1, 128000.00, 96000.00, 6, 1, NULL),
(N'PER-201', N'UltraWide Monitor 34"',  2, 34000.00, 24500.00, 40, 1, NULL),
(N'PER-202', N'4K Monitor 27"',         2, 26000.00, 18500.00, 52, 1, NULL),
(N'PER-203', N'Mechanical Keyboard K8', 2,  6500.00,  4100.00, 95, 1, NULL),
(N'PER-204', N'USB-C Triple Dock',      2, 12500.00,  8200.00, 44, 1, NULL),
(N'PER-205', N'HD Conference Cam',      2,  6500.00,  3900.00, 60, 1, NULL),
(N'NET-301', N'Mesh Router AX6000',     3, 18500.00, 12800.00, 29, 1, NULL),
(N'NET-302', N'Managed Switch 24-Port', 3, 24000.00, 16500.00, 15, 1, NULL),
(N'NET-303', N'Wi-Fi 6 Access Point',   3, 11000.00,  7300.00, 38, 1, NULL),
(N'NET-304', N'Legacy Router N300',     3,  3200.00,  1900.00,  4, 0, '2025-12-31'),
(N'STR-401', N'NVMe SSD 2TB',           4, 13500.00,  9400.00, 70, 1, NULL),
(N'STR-402', N'NVMe SSD 1TB',           4,  7500.00,  5100.00,110, 1, NULL),
(N'STR-403', N'4-Bay NAS Enclosure',    4, 38000.00, 27500.00, 12, 1, NULL),
(N'STR-404', N'External Backup 4TB',    4,  9800.00,  6900.00, 48, 1, NULL),
(N'SFT-501', N'Office Suite Annual',    5,  8500.00,  3000.00,500, 1, NULL),
(N'SFT-502', N'Endpoint Shield Pro',    5,  4200.00,  1400.00,500, 1, NULL),
(N'SFT-503', N'BI Analytics Seat',      5, 18500.00,  6500.00,250, 1, NULL);

-- 6. Orders (30) across 2025-2026
INSERT INTO dbo.Orders (CustomerId, SalesRepId, OrderDate, ShippedDate, Status, DiscountAmount, TotalAmount, Notes) VALUES
(1,  10, '2025-02-10', '2025-02-13', N'Delivered',  5000.00, 0, N'Q1 refresh'),
(3,  10, '2025-03-18', '2025-03-21', N'Delivered',  2000.00, 0, NULL),
(6,  10, '2025-05-05', '2025-05-08', N'Delivered', 10000.00, 0, N'New lab setup'),
(2,  11, '2025-06-12', '2025-06-16', N'Delivered',     0.00, 0, NULL),
(4,  11, '2025-07-20', '2025-07-24', N'Delivered',   500.00, 0, NULL),
(9,  10, '2025-08-14', '2025-08-17', N'Delivered',  4000.00, 0, N'Diagnostic wing'),
(5,  12, '2025-09-03', NULL,         N'Cancelled',     0.00, 0, N'Customer postponed'),
(7,  11, '2025-10-11', '2025-10-15', N'Delivered',  1500.00, 0, NULL),
(14, 10, '2025-11-19', '2025-11-22', N'Delivered',  8000.00, 0, N'Cloud cluster'),
(12, 12, '2025-12-04', '2025-12-08', N'Delivered',     0.00, 0, NULL),
(1,  10, '2026-01-15', '2026-01-18', N'Delivered',  3000.00, 0, N'Expansion order'),
(8,  13, '2026-01-28', '2026-02-01', N'Delivered',     0.00, 0, NULL),
(10, 12, '2026-02-11', '2026-02-14', N'Delivered',  1000.00, 0, NULL),
(3,  10, '2026-03-09', '2026-03-12', N'Delivered',  5000.00, 0, NULL),
(11, 13, '2026-03-22', '2026-03-27', N'Delivered',     0.00, 0, NULL),
(6,  10, '2026-04-14', '2026-04-17', N'Delivered',  6000.00, 0, NULL),
(13, 12, '2026-05-06', '2026-05-10', N'Delivered',     0.00, 0, NULL),
(15, 13, '2026-05-25', NULL,         N'Cancelled',     0.00, 0, N'Payment timeout'),
(14, 10, '2026-06-18', '2026-06-21', N'Delivered',  4500.00, 0, NULL),
(16, 13, '2026-07-02', '2026-07-06', N'Delivered',     0.00, 0, NULL),
(1,  10, '2026-08-08', '2026-08-11', N'Delivered',  2500.00, 0, NULL),
(9,  10, '2026-09-12', '2026-09-15', N'Delivered',  3500.00, 0, NULL),
(4,  11, '2026-09-30', '2026-10-04', N'Shipped',       0.00, 0, NULL),
(7,  11, '2026-10-16', '2026-10-19', N'Shipped',    1000.00, 0, NULL),
(2,  11, '2026-11-01', '2026-11-04', N'Shipped',       0.00, 0, NULL),
(17, 17, '2026-04-02', '2026-04-06', N'Delivered',     0.00, 0, N'Final order before account closed'),
(6,  10, '2026-11-18', NULL,         N'Processing', 2000.00, 0, N'Awaiting GPU rack'),
(12, 12, '2026-12-01', NULL,         N'Processing',    0.00, 0, NULL),
(10, 12, '2026-12-10', NULL,         N'Pending',       0.00, 0, NULL),
(14, 10, '2026-12-15', NULL,         N'Pending',    3000.00, 0, N'Year-end procurement');

-- 7. OrderItems (60+ line items across orders)
INSERT INTO dbo.OrderItems (OrderId, ProductId, Quantity, UnitPrice) VALUES
(1,  1,  3, 82000.00), (1,  5,  3, 34000.00), (1,  18, 5,  8500.00),
(2,  3,  2, 52000.00), (2,  14, 4, 13500.00),
(3,  4,  2, 128000.00),(3,  11, 2, 24000.00), (3,  16, 1, 38000.00),
(4,  2,  1, 64000.00), (4,  6,  2, 26000.00),
(5,  7,  4,  6500.00), (5,  9,  2,  6500.00),
(6,  1,  2, 82000.00), (6,  19,10,  4200.00), (6,  20, 4, 18500.00),
(7,  15, 5,  7500.00),
(8,  10, 2, 18500.00), (8,  12, 4, 11000.00),
(9,  4,  1, 128000.00),(9,  16, 2, 38000.00), (9,  14, 6, 13500.00),
(10, 2,  1, 64000.00), (10, 8,  2, 12500.00),
(11, 1,  2, 82000.00), (11, 5,  2, 34000.00),
(12, 7,  2,  6500.00), (12, 17, 3,  9800.00),
(13, 10, 1, 18500.00), (13, 15, 4,  7500.00),
(14, 3,  3, 52000.00), (14, 18, 6,  8500.00), (14, 19, 6,  4200.00),
(15, 6,  1, 26000.00), (15, 8,  1, 12500.00),
(16, 1,  4, 82000.00), (16, 20, 5, 18500.00),
(17, 15, 2,  7500.00), (17, 7,  1,  6500.00),
(18, 13, 2,  3200.00),
(19, 11, 3, 24000.00), (19, 12, 6, 11000.00), (19, 14, 4, 13500.00),
(20, 18, 2,  8500.00), (20, 19, 2,  4200.00),
(21, 2,  2, 64000.00), (21, 6,  2, 26000.00),
(22, 16, 1, 38000.00), (22, 14, 5, 13500.00), (22, 17, 4,  9800.00),
(23, 8,  3, 12500.00), (23, 9,  3,  6500.00),
(24, 3,  1, 52000.00), (24, 5,  1, 34000.00),
(25, 15, 6,  7500.00), (25, 17, 2,  9800.00),
(26, 13, 3,  3200.00), (26, 7,  2,  6500.00),
(27, 4,  1, 128000.00),(27, 20, 2, 18500.00),
(28, 6,  2, 26000.00), (28, 8,  2, 12500.00),
(29, 10, 2, 18500.00), (29, 12, 2, 11000.00),
(30, 1,  2, 82000.00), (30, 14, 4, 13500.00);

-- Recompute Orders.TotalAmount = SUM(OrderItems.LineTotal) - DiscountAmount
UPDATE o
SET o.TotalAmount = CASE
    WHEN s.SubTotal - o.DiscountAmount < 0 THEN 0
    ELSE s.SubTotal - o.DiscountAmount
END
FROM dbo.Orders o
INNER JOIN (
    SELECT OrderId, SUM(LineTotal) AS SubTotal
    FROM dbo.OrderItems
    GROUP BY OrderId
) s ON s.OrderId = o.OrderId;

-- 8. Invoices (for non-cancelled, non-pending orders)
INSERT INTO dbo.Invoices (OrderId, InvoiceDate, DueDate, InvoiceAmt, Status)
SELECT
    o.OrderId,
    o.OrderDate,
    DATEADD(DAY, 30, o.OrderDate),
    o.TotalAmount,
    CASE
        WHEN o.OrderId IN (21, 22) THEN N'Overdue'
        WHEN o.OrderId IN (23, 24) THEN N'PartiallyPaid'
        WHEN o.OrderId IN (25, 27, 28) THEN N'Open'
        ELSE N'Paid'
    END
FROM dbo.Orders o
WHERE o.Status IN (N'Delivered', N'Shipped', N'Processing');

-- 9. Payments (full payments for Paid invoices, partial for PartiallyPaid)
INSERT INTO dbo.Payments (InvoiceId, PaymentDate, Amount, Method)
SELECT
    i.InvoiceId,
    DATEADD(DAY, 10, i.InvoiceDate),
    CASE
        WHEN i.Status = N'PartiallyPaid' THEN ROUND(i.InvoiceAmt * 0.50, 2)
        ELSE i.InvoiceAmt
    END,
    CASE (i.InvoiceId % 4)
        WHEN 0 THEN N'BankTransfer'
        WHEN 1 THEN N'UPI'
        WHEN 2 THEN N'Card'
        ELSE N'Cash'
    END
FROM dbo.Invoices i
WHERE i.Status IN (N'Paid', N'PartiallyPaid');

-- 10. OrderStatusHistory (sample audit transitions)
INSERT INTO dbo.OrderStatusHistory (OrderId, OldStatus, NewStatus, ChangedAt, ChangedBy)
SELECT
    o.OrderId,
    NULL,
    N'Pending',
    DATEADD(HOUR, 9, CAST(o.OrderDate AS DATETIME2)),
    o.SalesRepId
FROM dbo.Orders o;

INSERT INTO dbo.OrderStatusHistory (OrderId, OldStatus, NewStatus, ChangedAt, ChangedBy)
SELECT
    o.OrderId,
    N'Pending',
    o.Status,
    DATEADD(DAY, 1, DATEADD(HOUR, 15, CAST(o.OrderDate AS DATETIME2))),
    5
FROM dbo.Orders o
WHERE o.Status <> N'Pending';

-- Quick sanity summary
SELECT 'Departments' AS TableName, COUNT(*) AS RowCnt FROM dbo.Departments
UNION ALL SELECT 'Employees', COUNT(*) FROM dbo.Employees
UNION ALL SELECT 'Customers', COUNT(*) FROM dbo.Customers
UNION ALL SELECT 'Categories', COUNT(*) FROM dbo.Categories
UNION ALL SELECT 'Products', COUNT(*) FROM dbo.Products
UNION ALL SELECT 'Orders', COUNT(*) FROM dbo.Orders
UNION ALL SELECT 'OrderItems', COUNT(*) FROM dbo.OrderItems
UNION ALL SELECT 'Invoices', COUNT(*) FROM dbo.Invoices
UNION ALL SELECT 'Payments', COUNT(*) FROM dbo.Payments
UNION ALL SELECT 'OrderStatusHistory', COUNT(*) FROM dbo.OrderStatusHistory;
GO
