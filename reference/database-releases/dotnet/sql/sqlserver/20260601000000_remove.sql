DECLARE @var1 nvarchar(max);
SELECT @var1 = QUOTENAME(OBJECT_NAME([c].[default_object_id]))
FROM [sys].[columns] [c]
WHERE [c].[object_id] = OBJECT_ID(N'[app].[item]') AND [c].[name] = N'code';
IF @var1 IS NOT NULL EXEC(N'ALTER TABLE [app].[item] DROP CONSTRAINT ' + @var1 + ';');
ALTER TABLE [app].[item] DROP COLUMN [code];
