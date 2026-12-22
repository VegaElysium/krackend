-- Additive SQL Server runtime history upgrade. Run against the selected Runtime
-- database before upgrading its application. Host migration history remains host-owned.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.RuntimeArtifactDeploymentHistory', N'U') IS NULL
    THROW 51000, 'Provision the existing runtime history schema before this upgrade.', 1;
IF COL_LENGTH(N'dbo.RuntimeArtifactDeploymentHistory', N'AppliedBy') IS NULL
    ALTER TABLE dbo.RuntimeArtifactDeploymentHistory ADD AppliedBy nvarchar(256) NULL;
IF COL_LENGTH(N'dbo.RuntimeArtifactDeploymentHistory', N'PromotedBy') IS NULL
    ALTER TABLE dbo.RuntimeArtifactDeploymentHistory ADD PromotedBy nvarchar(256) NULL;
COMMIT TRANSACTION;
