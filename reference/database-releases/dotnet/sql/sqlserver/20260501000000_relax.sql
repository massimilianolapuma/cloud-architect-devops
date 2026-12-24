DROP INDEX [ux_item_code] ON [app].[item];
DECLARE @var nvarchar(max);
SELECT @var = QUOTENAME(OBJECT_NAME([c].[default_object_id]))
FROM [sys].[columns] [c]
WHERE [c].[object_id] = OBJECT_ID(N'[app].[item]') AND [c].[name] = N'code';
IF @var IS NOT NULL EXEC(N'ALTER TABLE [app].[item] DROP CONSTRAINT ' + @var + ';');
ALTER TABLE [app].[item] ALTER COLUMN [code] varchar(8) NULL;
CREATE UNIQUE INDEX [ux_item_number] ON [app].[item] ([number]) WHERE [number] IS NOT NULL;
