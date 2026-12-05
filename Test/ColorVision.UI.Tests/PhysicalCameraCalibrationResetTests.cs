using ColorVision.Engine;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.Types;
using SqlSugar;

namespace ColorVision.UI.Tests;

public sealed class PhysicalCameraCalibrationResetTests
{
    [Fact]
    public void ResetRemovesOnlyTheSelectedCamerasCalibrationRows()
    {
        using var database = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = "Data Source=:memory:",
            DbType = DbType.Sqlite,
            InitKeyType = InitKeyType.Attribute,
            IsAutoCloseConnection = false
        });
        database.CodeFirst.InitTables(typeof(SysResourceModel), typeof(SysResourceGoupModel),
            typeof(ModMasterModel), typeof(ModDetailModel));

        const string cameraConfig = "{\"CameraID\":\"camera\"}";
        int cameraId = AddResource("camera", ServiceTypes.PhyCamera, value: cameraConfig);
        int otherCameraId = AddResource("other-camera", ServiceTypes.PhyCamera);
        int relatedMotorId = AddResource("motor", ServiceTypes.Motor, cameraId);
        AddResource("calibration-group", ServiceTypes.Group, cameraId);
        AddResource("uniformity", ServiceTypes.Uniformity, cameraId);
        int otherCameraCalibrationId = AddResource("other-uniformity", ServiceTypes.Uniformity, otherCameraId);

        AddTemplate("calibration", cameraId, dictionaryId: 2);
        int otherTemplateId = AddTemplate("non-calibration", cameraId, dictionaryId: 17);
        int otherTenantTemplateId = AddTemplate("other-tenant", cameraId, dictionaryId: 2, tenantId: 9);
        int otherCameraTemplateId = AddTemplate("other-camera-calibration", otherCameraId, dictionaryId: 2);

        PhyCamera.ResetDatabaseCalibration(database, cameraId, static () => true);

        Assert.Equal(new[] { cameraId, otherCameraId, relatedMotorId, otherCameraCalibrationId },
            database.Queryable<SysResourceModel>().OrderBy(row => row.Id).Select(row => row.Id).ToList());
        Assert.Equal(cameraConfig, database.Queryable<SysResourceModel>().InSingle(cameraId).Value);
        int[] preservedTemplateIds = [otherTemplateId, otherTenantTemplateId, otherCameraTemplateId];
        Assert.Equal(preservedTemplateIds, database.Queryable<ModMasterModel>().OrderBy(row => row.Id).Select(row => row.Id).ToList());
        Assert.Equal(preservedTemplateIds, database.Queryable<ModDetailModel>().OrderBy(row => row.Pid).Select(row => row.Pid).ToList());

        int AddResource(string code, ServiceTypes type, int? parentId = null, string? value = null) =>
            database.Insertable(new SysResourceModel { Code = code, Name = code, Type = (int)type, Pid = parentId, Value = value })
                .ExecuteReturnIdentity();

        int AddTemplate(string name, int resourceId, int dictionaryId, int tenantId = 0)
        {
            int id = database.Insertable(new ModMasterModel
            {
                Name = name, Pid = dictionaryId, ResourceId = resourceId, TenantId = tenantId
            }).ExecuteReturnIdentity();
            database.Insertable(new ModDetailModel { Pid = id, ValueA = name }).ExecuteCommand();
            return id;
        }
    }
}
