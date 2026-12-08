using Microsoft.EntityFrameworkCore;

namespace Baat.Infrastructure;

public static class MessageSchema
{
    // EnsureCreated does not update existing development databases.
    public static Task UpgradeAsync(ChatDb db, CancellationToken ct = default) => db.Database.ExecuteSqlRawAsync(Sql, ct);

    public const string Sql = """
        IF COL_LENGTH('dbo.AspNetUsers', 'AccountStatus') IS NULL
            ALTER TABLE [dbo].[AspNetUsers] ADD [AccountStatus] nvarchar(20) NOT NULL
                CONSTRAINT [DF_AspNetUsers_AccountStatus] DEFAULT 'Pending';
        IF COL_LENGTH('dbo.AspNetUsers', 'IsAdmin') IS NULL
            ALTER TABLE [dbo].[AspNetUsers] ADD [IsAdmin] bit NOT NULL
                CONSTRAINT [DF_AspNetUsers_IsAdmin] DEFAULT 0;
        IF COL_LENGTH('dbo.AspNetUsers', 'Avatar') IS NULL
            ALTER TABLE [dbo].[AspNetUsers] ADD [Avatar] varbinary(max) NULL;
        IF COL_LENGTH('dbo.AspNetUsers', 'AvatarContentType') IS NULL
            ALTER TABLE [dbo].[AspNetUsers] ADD [AvatarContentType] nvarchar(30) NULL;
        IF COL_LENGTH('dbo.AspNetUsers', 'AvatarVersion') IS NULL
            ALTER TABLE [dbo].[AspNetUsers] ADD [AvatarVersion] uniqueidentifier NULL;
        IF OBJECT_ID('dbo.UserAudit', 'U') IS NULL
        BEGIN
            CREATE TABLE [dbo].[UserAudit] (
                [Id] uniqueidentifier NOT NULL PRIMARY KEY,
                [At] datetimeoffset NOT NULL,
                [ActorId] uniqueidentifier NOT NULL,
                [UserId] uniqueidentifier NOT NULL,
                [Detail] nvarchar(500) NOT NULL);
            CREATE INDEX [IX_UserAudit_At] ON [dbo].[UserAudit] ([At]);
        END;

        IF COL_LENGTH('dbo.AspNetUsers', 'HasPresencePreference') IS NULL
            ALTER TABLE [dbo].[AspNetUsers] ADD [HasPresencePreference] bit NOT NULL
                CONSTRAINT [DF_AspNetUsers_HasPresencePreference] DEFAULT 0;

        IF OBJECT_ID('dbo.DeliveryReceipt', 'U') IS NULL
        BEGIN
            CREATE TABLE [dbo].[DeliveryReceipt] (
                [Id] uniqueidentifier NOT NULL PRIMARY KEY,
                [CreatedAt] datetimeoffset NOT NULL,
                [MessageId] uniqueidentifier NOT NULL REFERENCES [dbo].[Messages]([Id]) ON DELETE CASCADE,
                [UserId] uniqueidentifier NOT NULL REFERENCES [dbo].[AspNetUsers]([Id]) ON DELETE CASCADE,
                [DeliveredAt] datetimeoffset NOT NULL);
            CREATE UNIQUE INDEX [IX_DeliveryReceipt_MessageId_UserId] ON [dbo].[DeliveryReceipt] ([MessageId], [UserId]);
        END;

        IF COL_LENGTH('dbo.Messages', 'RichContent') IS NULL
            ALTER TABLE [dbo].[Messages] ADD [RichContent] nvarchar(max) NULL;
        IF COL_LENGTH('dbo.Messages', 'DeletedAt') IS NULL
            ALTER TABLE [dbo].[Messages] ADD [DeletedAt] datetimeoffset NULL;
        IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Messages')
            AND name = 'Content' AND max_length <> -1)
            ALTER TABLE [dbo].[Messages] ALTER COLUMN [Content] nvarchar(max) NOT NULL;
        """;
}
