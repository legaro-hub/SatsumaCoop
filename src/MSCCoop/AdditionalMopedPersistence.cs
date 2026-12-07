using System;
using System.IO;

namespace MSCCoop;

// Called by the host's single-threaded save coordinator. No Unity or native ES2
// actions and no guest disk I/O. A world load retires every earlier save stage.
sealed class AdditionalMopedPersistence(AdditionalMopedCampaignStore store)
{
    string world, revision = ""; object binding; bool host, metadataBad;
    AdditionalMopedRecord[] loaded, staged; string stagedWorld, stagedRevision; object stagedBinding;
    public bool CanCreate => !metadataBad;
    public bool IsHost => host;
    public bool HasStagedSave => staged != null;
    public string Status { get; private set; } = "Данные дополнительных мопедов ещё не загружены";
    public bool LastSaveSucceeded { get; private set; }
    public void LoadWorld(string value, object sessionBinding, bool isHost, byte[] transferredData = null)
    {
        ClearStage(); loaded = null; revision = ""; world = null; binding = null; host = false; metadataBad = false; LastSaveSucceeded = false;
        if (sessionBinding == null && !isHost) { Status = "Сеансовые копии дополнительных мопедов вне кооператива"; return; }
        if (!PlayerLocationStore.ValidKey(value) || sessionBinding == null)
        { metadataBad = true; Status = "Неизвестный мир дополнительных мопедов"; return; }
        world = value; binding = sessionBinding; host = isHost;
        if (!host)
        {
            try
            {
                loaded = transferredData == null ? null : AdditionalMopedCampaignStore.Decode(transferredData, world);
                Status = loaded == null ? "Дополнительные мопеды появятся рядом со штатным" : "Получены положения дополнительных мопедов хоста";
            }
            catch (Exception e) { metadataBad = true; Status = "Получены неверные положения дополнительных мопедов: " + e.Message; }
            return;
        }
        try
        { loaded = store.Load(world, out revision); Status = loaded == null ? "Дополнительные мопеды появятся рядом со штатным" : "Загружены сохранённые положения дополнительных мопедов"; }
        catch (Exception e) { metadataBad = true; Status = "Данные дополнительных мопедов повреждены: " + e.Message; }
    }
    // A virtual world-transfer entry only; never writes native/client save files.
    public byte[] ExportTransfer(string value, object sessionBinding, bool isHost)
    {
        if (!Current(value, sessionBinding, isHost)) throw new IOException("Положения дополнительных мопедов не подтверждены: " + Status);
        return loaded == null ? null : AdditionalMopedCampaignStore.Encode(world, loaded);
    }
    public bool TrySavedPose(byte id, out AdditionalMopedRecord value)
    {
        value = default(AdditionalMopedRecord);
        if (!CanCreate || loaded == null || id < 2 || id > 3) return false;
        value = loaded[id - 2]; return true;
    }
    bool Current(string value, object sessionBinding, bool isHost) => binding != null && CanCreate && host && isHost && value == world && ReferenceEquals(binding, sessionBinding);
    // Fence the scope before retiring its previous stage or reading live transforms.
    // A delayed callback from another world/session must not alter this save.
    public bool BeginSavePreparation(string value, object sessionBinding, bool isHost)
    {
        if (!Current(value, sessionBinding, isHost)) return false;
        ClearStage(); LastSaveSucceeded = false; return true;
    }
    public bool CaptureSave(string value, object sessionBinding, bool isHost, AdditionalMopedRecord[] records)
    {
        if (!BeginSavePreparation(value, sessionBinding, isHost)) return false;
        try
        {
            // Validate and copy through the real bounded codec; no caller array is retained.
            var copy = AdditionalMopedCampaignStore.Decode(AdditionalMopedCampaignStore.Encode(world, records), world);
            staged = copy; stagedWorld = world; stagedBinding = binding; stagedRevision = revision;
            Status = "Положение дополнительных мопедов подготовлено к сохранению"; return true;
        }
        catch (Exception e) { Status = "Положение дополнительных мопедов не подготовлено: " + e.Message; return false; }
    }
    public bool SaveCompleted(string value, object sessionBinding, bool isHost)
    {
        if (!Current(value, sessionBinding, isHost) || staged == null) return false;
        LastSaveSucceeded = false;
        var records = staged; var expected = stagedRevision;
        bool same = stagedWorld == world && ReferenceEquals(stagedBinding, binding);
        ClearStage();
        if (!same) { Status = "Сохранение дополнительных мопедов отменено: мир или хост изменился"; return false; }
        try
        {
            revision = store.Save(world, records, expected); loaded = records;
            LastSaveSucceeded = true; Status = "Положение дополнительных мопедов сохранено"; return true;
        }
        catch (Exception e) { metadataBad = true; Status = "Положение дополнительных мопедов не сохранено: " + e.Message; return false; }
    }
    void ClearStage() { staged = null; stagedWorld = stagedRevision = null; stagedBinding = null; }
    public void CancelSavePreparation() { ClearStage(); LastSaveSucceeded = false; }
    public void Detach()
    {
        ClearStage(); loaded = null; revision = ""; world = null; binding = null; host = metadataBad = false; LastSaveSucceeded = false;
        Status = "Сеанс дополнительных мопедов завершён";
    }
}
