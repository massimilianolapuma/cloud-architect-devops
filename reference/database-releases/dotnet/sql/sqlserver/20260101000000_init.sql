CREATE TABLE [app].[item] (
    [id] bigint NOT NULL,
    [label] nvarchar(200) NULL,
    [code] varchar(8) NOT NULL,
    [status] varchar(20) NOT NULL DEFAULT 'active',
    CONSTRAINT [pk_item] PRIMARY KEY ([id])
);
CREATE UNIQUE INDEX [ux_item_code] ON [app].[item] ([code]) WHERE [code] IS NOT NULL;
