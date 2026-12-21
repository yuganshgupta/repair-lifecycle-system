-- F1 / F2: optional READ-ONLY inventory of your existing development database.
-- Open in SSMS, select RepairLifecycleDb in the database dropdown, then execute.
-- No customer details, credentials, image bytes, modifications, or cache clearing.

SELECT DB_NAME() AS CurrentDatabase, @@VERSION AS SqlServerVersion;

SELECT s.name AS SchemaName, t.name AS TableName,
       SUM(p.rows) AS ApproximateRowCount
FROM sys.tables t
JOIN sys.schemas s ON s.schema_id=t.schema_id
JOIN sys.partitions p ON p.object_id=t.object_id AND p.index_id IN (0,1)
WHERE s.name=N'dbo' AND t.name IN (N'Complaints',N'Users',N'Attachments',
    N'ComplaintStatusHistories',N'Quotes',N'QuoteItems',N'RepairDisputes',N'BusinessActivityEvents')
GROUP BY s.name,t.name ORDER BY t.name;

SELECT t.name AS TableName, i.name AS IndexName, i.type_desc AS IndexType,
       i.is_primary_key, i.is_unique, ic.key_ordinal, ic.is_descending_key,
       ic.is_included_column, c.name AS ColumnName, i.has_filter, i.filter_definition
FROM sys.tables t
JOIN sys.schemas s ON s.schema_id=t.schema_id
JOIN sys.indexes i ON i.object_id=t.object_id AND i.index_id>0 AND i.is_hypothetical=0
JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
WHERE s.name=N'dbo' AND t.name IN (N'Complaints',N'Users',N'Attachments',
    N'ComplaintStatusHistories',N'Quotes',N'QuoteItems',N'RepairDisputes',N'BusinessActivityEvents')
ORDER BY t.name,i.name,ic.key_ordinal,ic.index_column_id;
