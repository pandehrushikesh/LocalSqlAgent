-- ============================================================================
-- LocalSqlAgent V1 Test Database Schema: SqlAgentLab
-- Target: SQL Server 2019/2022/2025 (Express, Developer, or LocalDB)
-- Safe to re-run: drops & recreates tables inside SqlAgentLab only.
-- ============================================================================

IF DB_ID(N'SqlAgentLab') IS NULL
BEGIN
    CREATE DATABASE SqlAgentLab;
END
GO

USE SqlAgentLab;
GO

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- Drop child tables first for idempotent re-runs
IF OBJECT_ID(N'dbo.OrderStatusHistory', N'U') IS NOT NULL DROP TABLE dbo.OrderStatusHistory;
IF OBJECT_ID(N'dbo.Payments', N'U') IS NOT NULL DROP TABLE dbo.Payments;
IF OBJECT_ID(N'dbo.Invoices', N'U') IS NOT NULL DROP TABLE dbo.Invoices;
IF OBJECT_ID(N'dbo.OrderItems', N'U') IS NOT NULL DROP TABLE dbo.OrderItems;
IF OBJECT_ID(N'dbo.Orders', N'U') IS NOT NULL DROP TABLE dbo.Orders;
IF OBJECT_ID(N'dbo.Products', N'U') IS NOT NULL DROP TABLE dbo.Products;
IF OBJECT_ID(N'dbo.Categories', N'U') IS NOT NULL DROP TABLE dbo.Categories;
IF OBJECT_ID(N'dbo.Customers', N'U') IS NOT NULL DROP TABLE dbo.Customers;
IF OBJECT_ID(N'dbo.Employees', N'U') IS NOT NULL DROP TABLE dbo.Employees;
IF OBJECT_ID(N'dbo.Departments', N'U') IS NOT NULL DROP TABLE dbo.Departments;
GO

CREATE TABLE dbo.Departments (
    DepartmentId   INT           IDENTITY(1,1) PRIMARY KEY,
    DepartmentName NVARCHAR(100) NOT NULL UNIQUE,
    Location       NVARCHAR(100) NOT NULL,
    Budget         DECIMAL(14,2) NOT NULL
);

CREATE TABLE dbo.Employees (
    EmployeeId    INT           IDENTITY(1,1) PRIMARY KEY,
    FirstName     NVARCHAR(60)  NOT NULL,
    LastName      NVARCHAR(60)  NOT NULL,
    JobTitle      NVARCHAR(100) NOT NULL,
    DepartmentId  INT           NOT NULL REFERENCES dbo.Departments(DepartmentId),
    ManagerId     INT           NULL REFERENCES dbo.Employees(EmployeeId),
    HireDate      DATE          NOT NULL,
    IsActive      BIT           NOT NULL DEFAULT 1,
    -- Synthetic sensitive-style columns (great for testing governance BlockedColumns)
    Salary        DECIMAL(12,2) NOT NULL,
    TaxIdLast4    CHAR(4)       NULL,
    PersonalEmail NVARCHAR(150) NULL
);

CREATE TABLE dbo.Customers (
    CustomerId   INT           IDENTITY(1,1) PRIMARY KEY,
    CustomerName NVARCHAR(120) NOT NULL,
    Segment      NVARCHAR(40)  NOT NULL CHECK (Segment IN (N'Retail', N'Enterprise', N'SMB')),
    City         NVARCHAR(80)  NOT NULL,
    State        NVARCHAR(60)  NOT NULL,
    Country      NVARCHAR(60)  NOT NULL DEFAULT N'India',
    SignupDate   DATE          NOT NULL,
    IsActive     BIT           NOT NULL DEFAULT 1,
    Email        NVARCHAR(150) NULL,
    Phone        NVARCHAR(30)  NULL
);

CREATE TABLE dbo.Categories (
    CategoryId   INT           IDENTITY(1,1) PRIMARY KEY,
    CategoryName NVARCHAR(80)  NOT NULL UNIQUE,
    Description  NVARCHAR(250) NULL
);

CREATE TABLE dbo.Products (
    ProductId        INT           IDENTITY(1,1) PRIMARY KEY,
    Sku              NVARCHAR(30)  NOT NULL UNIQUE,
    ProductName      NVARCHAR(120) NOT NULL,
    CategoryId       INT           NOT NULL REFERENCES dbo.Categories(CategoryId),
    UnitPrice        DECIMAL(10,2) NOT NULL CHECK (UnitPrice >= 0),
    CostPrice        DECIMAL(10,2) NOT NULL CHECK (CostPrice >= 0),
    StockQty         INT           NOT NULL DEFAULT 0,
    IsActive         BIT           NOT NULL DEFAULT 1,
    DiscontinuedDate DATE          NULL
);

CREATE TABLE dbo.Orders (
    OrderId        INT           IDENTITY(1,1) PRIMARY KEY,
    CustomerId     INT           NOT NULL REFERENCES dbo.Customers(CustomerId),
    SalesRepId     INT           NULL REFERENCES dbo.Employees(EmployeeId),
    OrderDate      DATE          NOT NULL,
    ShippedDate    DATE          NULL,
    Status         NVARCHAR(30)  NOT NULL CHECK (Status IN (N'Pending', N'Processing', N'Shipped', N'Delivered', N'Cancelled')),
    DiscountAmount DECIMAL(10,2) NOT NULL DEFAULT 0,
    TotalAmount    DECIMAL(12,2) NOT NULL DEFAULT 0,
    Notes          NVARCHAR(250) NULL
);

CREATE TABLE dbo.OrderItems (
    OrderItemId INT           IDENTITY(1,1) PRIMARY KEY,
    OrderId     INT           NOT NULL REFERENCES dbo.Orders(OrderId),
    ProductId   INT           NOT NULL REFERENCES dbo.Products(ProductId),
    Quantity    INT           NOT NULL CHECK (Quantity > 0),
    UnitPrice   DECIMAL(10,2) NOT NULL CHECK (UnitPrice >= 0),
    LineTotal   AS (CONVERT(DECIMAL(12,2), Quantity * UnitPrice)) PERSISTED
);

CREATE TABLE dbo.Invoices (
    InvoiceId   INT           IDENTITY(1,1) PRIMARY KEY,
    OrderId     INT           NOT NULL UNIQUE REFERENCES dbo.Orders(OrderId),
    InvoiceDate DATE          NOT NULL,
    DueDate     DATE          NOT NULL,
    InvoiceAmt  DECIMAL(12,2) NOT NULL,
    Status      NVARCHAR(30)  NOT NULL CHECK (Status IN (N'Open', N'PartiallyPaid', N'Paid', N'Overdue', N'Void'))
);

CREATE TABLE dbo.Payments (
    PaymentId   INT           IDENTITY(1,1) PRIMARY KEY,
    InvoiceId   INT           NOT NULL REFERENCES dbo.Invoices(InvoiceId),
    PaymentDate DATE          NOT NULL,
    Amount      DECIMAL(12,2) NOT NULL CHECK (Amount > 0),
    Method      NVARCHAR(30)  NOT NULL CHECK (Method IN (N'UPI', N'Card', N'BankTransfer', N'Cash'))
);

CREATE TABLE dbo.OrderStatusHistory (
    HistoryId INT          IDENTITY(1,1) PRIMARY KEY,
    OrderId   INT          NOT NULL REFERENCES dbo.Orders(OrderId),
    OldStatus NVARCHAR(30) NULL,
    NewStatus NVARCHAR(30) NOT NULL,
    ChangedAt DATETIME2    NOT NULL DEFAULT SYSUTCDATETIME(),
    ChangedBy INT          NULL REFERENCES dbo.Employees(EmployeeId)
);
GO

-- Helpful indexes for common join & filter patterns
CREATE INDEX IX_Employees_DepartmentId ON dbo.Employees(DepartmentId);
CREATE INDEX IX_Products_CategoryId ON dbo.Products(CategoryId);
CREATE INDEX IX_Orders_CustomerId_OrderDate ON dbo.Orders(CustomerId, OrderDate);
CREATE INDEX IX_Orders_Status ON dbo.Orders(Status);
CREATE INDEX IX_OrderItems_OrderId ON dbo.OrderItems(OrderId);
CREATE INDEX IX_OrderItems_ProductId ON dbo.OrderItems(ProductId);
CREATE INDEX IX_Invoices_Status_DueDate ON dbo.Invoices(Status, DueDate);
CREATE INDEX IX_Payments_InvoiceId ON dbo.Payments(InvoiceId);
CREATE INDEX IX_OrderStatusHistory_OrderId ON dbo.OrderStatusHistory(OrderId);
GO

-- Extended descriptions (read automatically by SqlAgent.Schema!)
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Company departments and annual operating budgets',
    @level0type=N'SCHEMA', @level0name=N'dbo', @level1type=N'TABLE', @level1name=N'Departments';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Employees with self-referencing ManagerId and synthetic sensitive fields (Salary, TaxIdLast4, PersonalEmail)',
    @level0type=N'SCHEMA', @level0name=N'dbo', @level1type=N'TABLE', @level1name=N'Employees';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Order headers; Cancelled orders should usually be excluded from revenue queries',
    @level0type=N'SCHEMA', @level0name=N'dbo', @level1type=N'TABLE', @level1name=N'Orders';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Customer master; some customers intentionally have zero orders for LEFT JOIN tests',
    @level0type=N'SCHEMA', @level0name=N'dbo', @level1type=N'TABLE', @level1name=N'Customers';
GO
