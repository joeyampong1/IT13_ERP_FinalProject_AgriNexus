using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using AgriNexus.DataLayer;
using AgriNexus.DataLayer.Models;
using Microsoft.EntityFrameworkCore;

namespace AgriNexus.Services
{
    public class DatabaseSyncService
    {
        private readonly AgriNexusDbContext _localDb;
        private readonly IDbContextFactory<RemoteAgriNexusDbContext> _remoteFactory;

        public DatabaseSyncService(
            AgriNexusDbContext localDb,
            IDbContextFactory<RemoteAgriNexusDbContext> remoteFactory)
        {
            _localDb = localDb;
            _remoteFactory = remoteFactory;
        }

        public async Task<bool> IsRemoteOnlineAsync()
        {
            try
            {
                await using var remoteDb = await _remoteFactory.CreateDbContextAsync();
                return await remoteDb.Database.CanConnectAsync();
            }
            catch
            {
                return false;
            }
        }

        public async Task<(bool Success, int PushedCount, string Message)> SyncNowAsync(long? businessId = null)
        {
            try
            {
                await using var remoteDb = await _remoteFactory.CreateDbContextAsync();
                if (!await remoteDb.Database.CanConnectAsync())
                {
                    return (false, 0, "Remote server is offline. Changes remain saved locally.");
                }

                int pushed = 0;

                // 1. SubscriptionPlans
                var localPlans = await _localDb.SubscriptionPlans.AsNoTracking().ToListAsync();
                var remotePlans = await remoteDb.SubscriptionPlans.ToListAsync();
                var planIdMap = new Dictionary<long, long>();

                foreach (var lp in localPlans)
                {
                    var lpId = GetId(lp, "PlanId", "SubscriptionPlanId", "Id");
                    var lpName = GetStr(lp, "PlanName", "SubscriptionPlanName", "Name", "Title") ?? "";

                    var match = !string.IsNullOrWhiteSpace(lpName)
                        ? remotePlans.FirstOrDefault(r => string.Equals(
                            GetStr(r, "PlanName", "SubscriptionPlanName", "Name", "Title"),
                            lpName, StringComparison.OrdinalIgnoreCase))
                        : null;

                    if (match == null)
                    {
                        var clone = CloneEntity(lp, "PlanId", "SubscriptionPlanId", "Id");
                        remoteDb.SubscriptionPlans.Add(clone);
                        await remoteDb.SaveChangesAsync();
                        planIdMap[lpId] = GetId(clone, "PlanId", "SubscriptionPlanId", "Id");
                    }
                    else
                    {
                        CopyScalarProps(lp, match, "PlanId", "SubscriptionPlanId", "Id");
                        await remoteDb.SaveChangesAsync();
                        planIdMap[lpId] = GetId(match, "PlanId", "SubscriptionPlanId", "Id");
                    }
                    pushed++;
                }
                remoteDb.ChangeTracker.Clear();

                // 2. Businesses
                var localBusinesses = await _localDb.Businesses.AsNoTracking()
                    .Where(b => !businessId.HasValue || b.BusinessId == businessId.Value)
                    .ToListAsync();

                var bizIdMap = new Dictionary<long, long>();
                foreach (var lb in localBusinesses)
                {
                    var remoteBiz = await remoteDb.Businesses
                        .FirstOrDefaultAsync(r => r.BusinessName == lb.BusinessName);

                    if (remoteBiz == null)
                    {
                        var clone = CloneEntity(lb, "BusinessId");
                        remoteDb.Businesses.Add(clone);
                        await remoteDb.SaveChangesAsync();
                        bizIdMap[lb.BusinessId] = clone.BusinessId;
                    }
                    else
                    {
                        CopyScalarProps(lb, remoteBiz, "BusinessId");
                        await remoteDb.SaveChangesAsync();
                        bizIdMap[lb.BusinessId] = remoteBiz.BusinessId;
                    }
                    pushed++;
                }
                remoteDb.ChangeTracker.Clear();

                var allLocalBiz = await _localDb.Businesses.AsNoTracking().ToListAsync();
                var allRemoteBiz = await remoteDb.Businesses.AsNoTracking().ToListAsync();
                foreach (var b in allLocalBiz)
                {
                    if (!bizIdMap.ContainsKey(b.BusinessId))
                    {
                        var match = allRemoteBiz.FirstOrDefault(r => r.BusinessName == b.BusinessName);
                        if (match != null) bizIdMap[b.BusinessId] = match.BusinessId;
                    }
                }

                // 3. Subscriptions
                var localSubs = await _localDb.Subscriptions.AsNoTracking().ToListAsync();
                var remoteSubs = await remoteDb.Subscriptions.ToListAsync();
                foreach (var ls in localSubs)
                {
                    var lBizId = GetNullableId(ls, "BusinessId");
                    if (!lBizId.HasValue || !bizIdMap.TryGetValue(lBizId.Value, out var rBizId)) continue;
                    if (businessId.HasValue && lBizId.Value != businessId.Value) continue;

                    var lPlanId = GetNullableId(ls, "PlanId", "SubscriptionPlanId");
                    long? rPlanId = lPlanId.HasValue && planIdMap.TryGetValue(lPlanId.Value, out var mp) ? mp : lPlanId;

                    var existing = remoteSubs.FirstOrDefault(r => GetNullableId(r, "BusinessId") == rBizId);
                    if (existing == null)
                    {
                        var clone = CloneEntity(ls, "SubscriptionId", "Id");
                        SetId(clone, rBizId, "BusinessId");
                        if (rPlanId.HasValue) SetId(clone, rPlanId.Value, "PlanId", "SubscriptionPlanId");
                        remoteDb.Subscriptions.Add(clone);
                    }
                    else
                    {
                        CopyScalarProps(ls, existing, "SubscriptionId", "Id", "BusinessId");
                        if (rPlanId.HasValue) SetId(existing, rPlanId.Value, "PlanId", "SubscriptionPlanId");
                    }
                    pushed++;
                }
                await remoteDb.SaveChangesAsync();
                remoteDb.ChangeTracker.Clear();

                // 4. Branches
                var localBranches = await _localDb.Branches.AsNoTracking()
                    .Where(br => !businessId.HasValue || br.BusinessId == businessId.Value)
                    .ToListAsync();
                var branchIdMap = new Dictionary<long, long>();
                foreach (var lbr in localBranches)
                {
                    if (!bizIdMap.TryGetValue(lbr.BusinessId, out var rBizId)) continue;

                    var remoteBranch = await remoteDb.Branches
                        .FirstOrDefaultAsync(r => r.BusinessId == rBizId && r.BranchName == lbr.BranchName);

                    if (remoteBranch == null)
                    {
                        var clone = CloneEntity(lbr, "BranchId");
                        clone.BusinessId = rBizId;
                        remoteDb.Branches.Add(clone);
                        await remoteDb.SaveChangesAsync();
                        branchIdMap[lbr.BranchId] = clone.BranchId;
                    }
                    else
                    {
                        CopyScalarProps(lbr, remoteBranch, "BranchId", "BusinessId");
                        await remoteDb.SaveChangesAsync();
                        branchIdMap[lbr.BranchId] = remoteBranch.BranchId;
                    }
                    pushed++;
                }
                remoteDb.ChangeTracker.Clear();

                var allLocalBranches = await _localDb.Branches.AsNoTracking().ToListAsync();
                var allRemoteBranches = await remoteDb.Branches.AsNoTracking().ToListAsync();
                foreach (var br in allLocalBranches)
                {
                    if (!branchIdMap.ContainsKey(br.BranchId) && bizIdMap.TryGetValue(br.BusinessId, out var rBizId))
                    {
                        var match = allRemoteBranches.FirstOrDefault(r => r.BusinessId == rBizId && r.BranchName == br.BranchName);
                        if (match != null) branchIdMap[br.BranchId] = match.BranchId;
                    }
                }

                // 5. Users
                var localUsers = await _localDb.Users.AsNoTracking()
                    .Where(u => !businessId.HasValue || u.BusinessId == businessId.Value)
                    .ToListAsync();
                var userIdMap = new Dictionary<long, long>();
                foreach (var lu in localUsers)
                {
                    long? mappedBizId = lu.BusinessId.HasValue && bizIdMap.TryGetValue(lu.BusinessId.Value, out var rbId) ? rbId : null;
                    long? mappedBranchId = null;
                    var lUserBranchId = GetNullableId(lu, "BranchId");
                    if (lUserBranchId.HasValue && branchIdMap.TryGetValue(lUserBranchId.Value, out var rBrId))
                        mappedBranchId = rBrId;

                    var remoteUser = await remoteDb.Users.FirstOrDefaultAsync(r => r.Email == lu.Email);
                    if (remoteUser == null)
                    {
                        var clone = CloneEntity(lu, "UserId", "Id");
                        clone.BusinessId = mappedBizId;
                        if (mappedBranchId.HasValue) SetId(clone, mappedBranchId.Value, "BranchId");
                        remoteDb.Users.Add(clone);
                        await remoteDb.SaveChangesAsync();
                        userIdMap[GetId(lu, "UserId", "Id")] = GetId(clone, "UserId", "Id");
                    }
                    else
                    {
                        CopyScalarProps(lu, remoteUser, "UserId", "Id", "BusinessId", "BranchId");
                        remoteUser.BusinessId = mappedBizId;
                        if (mappedBranchId.HasValue) SetId(remoteUser, mappedBranchId.Value, "BranchId");
                        await remoteDb.SaveChangesAsync();
                        userIdMap[GetId(lu, "UserId", "Id")] = GetId(remoteUser, "UserId", "Id");
                    }
                    pushed++;
                }
                remoteDb.ChangeTracker.Clear();

                // 6. Suppliers, Customers, Workers
                pushed += await SyncSimpleTableAsync(remoteDb, _localDb.Suppliers, remoteDb.Suppliers, businessId, bizIdMap, branchIdMap, "SupplierId", "Id");
                var customerIdMap = await SyncMappedTableAsync(remoteDb, _localDb.Customers, remoteDb.Customers, businessId, bizIdMap, branchIdMap, "CustomerId", "Id");
                pushed += customerIdMap.Count;

                var workerIdMap = await SyncMappedTableAsync(remoteDb, _localDb.Workers, remoteDb.Workers, businessId, bizIdMap, branchIdMap, "WorkerId", "Id");
                pushed += workerIdMap.Count;

                // 7. Farms -> Plots -> CropCycles -> HarvestRecords -> ProductionCosts
                var farmIdMap = await SyncMappedTableAsync(remoteDb, _localDb.Farms, remoteDb.Farms, businessId, bizIdMap, branchIdMap, "FarmId", "Id");
                pushed += farmIdMap.Count;

                var localPlots = await _localDb.Plots.AsNoTracking().ToListAsync();
                var existingRemotePlots = await remoteDb.Plots.AsNoTracking().ToListAsync();
                var plotIdMap = new Dictionary<long, long>();
                foreach (var lp in localPlots)
                {
                    var lFarmId = GetNullableId(lp, "FarmId");
                    if (!lFarmId.HasValue || !farmIdMap.TryGetValue(lFarmId.Value, out var rFarmId)) continue;
                    var lPlotId = GetId(lp, "PlotId", "Id");
                    var plotName = GetStr(lp, "PlotName", "Name") ?? "";

                    var match = !string.IsNullOrWhiteSpace(plotName)
                        ? existingRemotePlots.FirstOrDefault(r => GetNullableId(r, "FarmId") == rFarmId && string.Equals(GetStr(r, "PlotName", "Name"), plotName, StringComparison.OrdinalIgnoreCase))
                        : null;

                    if (match != null)
                    {
                        plotIdMap[lPlotId] = GetId(match, "PlotId", "Id");
                    }
                    else
                    {
                        var clone = CloneEntity(lp, "PlotId", "Id");
                        SetId(clone, rFarmId, "FarmId");
                        RemapCommonFks(clone, bizIdMap, branchIdMap);
                        remoteDb.Plots.Add(clone);
                        await remoteDb.SaveChangesAsync();
                        plotIdMap[lPlotId] = GetId(clone, "PlotId", "Id");
                        pushed++;
                    }
                }
                remoteDb.ChangeTracker.Clear();

                var localCycles = await _localDb.CropCycles.AsNoTracking().ToListAsync();
                var existingRemoteCycles = await remoteDb.CropCycles.AsNoTracking().ToListAsync();
                var cycleIdMap = new Dictionary<long, long>();
                foreach (var lc in localCycles)
                {
                    var lPlotId = GetNullableId(lc, "PlotId");
                    if (!lPlotId.HasValue || !plotIdMap.TryGetValue(lPlotId.Value, out var rPlotId)) continue;
                    var lCycleId = GetId(lc, "CropCycleId", "CycleId", "Id");

                    var match = existingRemoteCycles.FirstOrDefault(r => GetNullableId(r, "PlotId") == rPlotId);
                    if (match != null)
                    {
                        cycleIdMap[lCycleId] = GetId(match, "CropCycleId", "CycleId", "Id");
                    }
                    else
                    {
                        var clone = CloneEntity(lc, "CropCycleId", "CycleId", "Id");
                        SetId(clone, rPlotId, "PlotId");
                        RemapCommonFks(clone, bizIdMap, branchIdMap);
                        remoteDb.CropCycles.Add(clone);
                        await remoteDb.SaveChangesAsync();
                        cycleIdMap[lCycleId] = GetId(clone, "CropCycleId", "CycleId", "Id");
                        pushed++;
                    }
                }
                remoteDb.ChangeTracker.Clear();

                var localHarvests = await _localDb.HarvestRecords.AsNoTracking()
                    .Where(h => !businessId.HasValue || h.BusinessId == businessId.Value)
                    .ToListAsync();
                var remoteHarvests = await remoteDb.HarvestRecords.AsNoTracking().ToListAsync();
                foreach (var grp in localHarvests.GroupBy(h => h.BusinessId))
                {
                    if (!bizIdMap.TryGetValue(grp.Key, out var rBizId)) continue;
                    var existingCount = remoteHarvests.Count(r => r.BusinessId == rBizId);
                    foreach (var lh in grp.Skip(existingCount))
                    {
                        var clone = CloneEntity(lh, "HarvestRecordId", "HarvestId", "Id");
                        clone.BusinessId = rBizId;
                        RemapCommonFks(clone, bizIdMap, branchIdMap);
                        RemapOrNullIfMissing(clone, plotIdMap, "PlotId");
                        RemapOrNullIfMissing(clone, cycleIdMap, "CropCycleId", "CycleId");
                        remoteDb.HarvestRecords.Add(clone);
                        pushed++;
                    }
                }
                await remoteDb.SaveChangesAsync();
                remoteDb.ChangeTracker.Clear();

                var localProdCosts = await _localDb.ProductionCosts.AsNoTracking().ToListAsync();
                var remoteProdCosts = await remoteDb.ProductionCosts.AsNoTracking().ToListAsync();
                foreach (var lpc in localProdCosts)
                {
                    var lBizId = GetNullableId(lpc, "BusinessId");
                    if (businessId.HasValue && lBizId.HasValue && lBizId.Value != businessId.Value) continue;
                    var rBizId = lBizId.HasValue && bizIdMap.TryGetValue(lBizId.Value, out var mb) ? mb : lBizId;
                    if (rBizId.HasValue && remoteProdCosts.Count(r => GetNullableId(r, "BusinessId") == rBizId.Value) >= localProdCosts.Count(x => GetNullableId(x, "BusinessId") == lBizId.Value))
                        continue;

                    var clone = CloneEntity(lpc, "ProductionCostId", "CostId", "Id");
                    RemapCommonFks(clone, bizIdMap, branchIdMap);
                    RemapOrNullIfMissing(clone, farmIdMap, "FarmId");
                    RemapOrNullIfMissing(clone, plotIdMap, "PlotId");
                    RemapOrNullIfMissing(clone, cycleIdMap, "CropCycleId", "CycleId");
                    remoteDb.ProductionCosts.Add(clone);
                    pushed++;
                }
                await remoteDb.SaveChangesAsync();
                remoteDb.ChangeTracker.Clear();

                // 8. InventoryItems -> StockMovements
                var invIdMap = await SyncMappedTableAsync(remoteDb, _localDb.InventoryItems, remoteDb.InventoryItems, businessId, bizIdMap, branchIdMap, "InventoryItemId", "ItemId", "Id");
                pushed += invIdMap.Count;

                var localMovements = await _localDb.StockMovements.AsNoTracking().ToListAsync();
                var remoteMovements = await remoteDb.StockMovements.AsNoTracking().ToListAsync();
                foreach (var grp in localMovements.GroupBy(m => GetNullableId(m, "InventoryItemId", "ItemId") ?? 0L))
                {
                    if (grp.Key == 0 || !invIdMap.TryGetValue(grp.Key, out var rItemId)) continue;
                    var existingCount = remoteMovements.Count(r => (GetNullableId(r, "InventoryItemId", "ItemId") ?? 0L) == rItemId);
                    foreach (var lm in grp.Skip(existingCount))
                    {
                        var clone = CloneEntity(lm, "StockMovementId", "MovementId", "Id");
                        SetId(clone, rItemId, "InventoryItemId", "ItemId");
                        RemapCommonFks(clone, bizIdMap, branchIdMap);
                        RemapOrNullIfMissing(clone, userIdMap, "UserId", "CreatedByUserId");
                        remoteDb.StockMovements.Add(clone);
                        pushed++;
                    }
                }
                await remoteDb.SaveChangesAsync();
                remoteDb.ChangeTracker.Clear();

                // 9. WorkAssignments & AttendanceLogs
                var localAssignments = await _localDb.WorkAssignments.AsNoTracking().ToListAsync();
                var remoteAssignments = await remoteDb.WorkAssignments.AsNoTracking().ToListAsync();
                foreach (var la in localAssignments)
                {
                    var lBizId = GetNullableId(la, "BusinessId");
                    if (businessId.HasValue && lBizId.HasValue && lBizId.Value != businessId.Value) continue;
                    var rBizId = lBizId.HasValue && bizIdMap.TryGetValue(lBizId.Value, out var mb) ? mb : lBizId;
                    if (rBizId.HasValue && remoteAssignments.Count(r => GetNullableId(r, "BusinessId") == rBizId.Value) >= localAssignments.Count(x => GetNullableId(x, "BusinessId") == lBizId.Value))
                        continue;

                    var clone = CloneEntity(la, "WorkAssignmentId", "AssignmentId", "Id");
                    RemapCommonFks(clone, bizIdMap, branchIdMap);
                    RemapOrNullIfMissing(clone, workerIdMap, "WorkerId");
                    RemapOrNullIfMissing(clone, farmIdMap, "FarmId");
                    RemapOrNullIfMissing(clone, plotIdMap, "PlotId");
                    remoteDb.WorkAssignments.Add(clone);
                    pushed++;
                }
                await remoteDb.SaveChangesAsync();
                remoteDb.ChangeTracker.Clear();

                var localAttendance = await _localDb.AttendanceLogs.AsNoTracking().ToListAsync();
                var remoteAttendance = await remoteDb.AttendanceLogs.AsNoTracking().ToListAsync();
                foreach (var lat in localAttendance)
                {
                    var lBizId = GetNullableId(lat, "BusinessId");
                    if (businessId.HasValue && lBizId.HasValue && lBizId.Value != businessId.Value) continue;
                    var rBizId = lBizId.HasValue && bizIdMap.TryGetValue(lBizId.Value, out var mb) ? mb : lBizId;
                    if (rBizId.HasValue && remoteAttendance.Count(r => GetNullableId(r, "BusinessId") == rBizId.Value) >= localAttendance.Count(x => GetNullableId(x, "BusinessId") == lBizId.Value))
                        continue;

                    var clone = CloneEntity(lat, "AttendanceLogId", "AttendanceId", "Id");
                    RemapCommonFks(clone, bizIdMap, branchIdMap);
                    RemapOrNullIfMissing(clone, workerIdMap, "WorkerId");
                    remoteDb.AttendanceLogs.Add(clone);
                    pushed++;
                }
                await remoteDb.SaveChangesAsync();
                remoteDb.ChangeTracker.Clear();

                // 10. CashDrawerSessions -> SalesOrders -> SalesItems -> Payments -> Expenses
                var localSessions = await _localDb.CashDrawerSessions.AsNoTracking().ToListAsync();
                var remoteSessions = await remoteDb.CashDrawerSessions.AsNoTracking().ToListAsync();
                var sessionIdMap = new Dictionary<long, long>();
                foreach (var ls in localSessions)
                {
                    var lSessId = GetId(ls, "CashDrawerSessionId", "SessionId", "Id");
                    var lBrId = GetNullableId(ls, "BranchId");
                    long? rBrId = lBrId.HasValue && branchIdMap.TryGetValue(lBrId.Value, out var mb) ? mb : null;

                    var existingSess = rBrId.HasValue
                        ? remoteSessions.FirstOrDefault(r => GetNullableId(r, "BranchId") == rBrId.Value)
                        : null;

                    if (existingSess != null)
                    {
                        sessionIdMap[lSessId] = GetId(existingSess, "CashDrawerSessionId", "SessionId", "Id");
                    }
                    else
                    {
                        var clone = CloneEntity(ls, "CashDrawerSessionId", "SessionId", "Id");
                        RemapCommonFks(clone, bizIdMap, branchIdMap);
                        RemapOrNullIfMissing(clone, userIdMap, "UserId", "CashierId");
                        remoteDb.CashDrawerSessions.Add(clone);
                        await remoteDb.SaveChangesAsync();
                        sessionIdMap[lSessId] = GetId(clone, "CashDrawerSessionId", "SessionId", "Id");
                        pushed++;
                    }
                }
                remoteDb.ChangeTracker.Clear();

                var localOrders = await _localDb.SalesOrders.AsNoTracking().ToListAsync();
                var remoteOrders = await remoteDb.SalesOrders.AsNoTracking().ToListAsync();
                var orderIdMap = new Dictionary<long, long>();
                foreach (var grp in localOrders.GroupBy(o => o.BranchId))
                {
                    if (!branchIdMap.TryGetValue(grp.Key, out var rBrId)) continue;
                    var existingForBranch = remoteOrders.Where(r => r.BranchId == rBrId).ToList();
                    foreach (var lo in grp.Skip(existingForBranch.Count))
                    {
                        var lOrderId = GetId(lo, "SaleId", "SalesOrderId", "SaleOrderID", "OrderId", "Id");
                        var clone = CloneEntity(lo, "SaleId", "SalesOrderId", "SaleOrderID", "OrderId", "Id");
                        clone.BranchId = rBrId;
                        RemapCommonFks(clone, bizIdMap, branchIdMap);
                        RemapOrNullIfMissing(clone, customerIdMap, "CustomerId");
                        RemapOrNullIfMissing(clone, sessionIdMap, "CashDrawerSessionId", "SessionId");
                        RemapOrNullIfMissing(clone, userIdMap, "UserId", "CashierId", "ProcessedByUserId");
                        remoteDb.SalesOrders.Add(clone);
                        await remoteDb.SaveChangesAsync();
                        orderIdMap[lOrderId] = GetId(clone, "SaleId", "SalesOrderId", "SaleOrderID", "OrderId", "Id");
                        pushed++;
                    }
                }
                remoteDb.ChangeTracker.Clear();

                var localSalesItems = await _localDb.SalesItems.AsNoTracking().ToListAsync();
                var remoteSalesItems = await remoteDb.SalesItems.AsNoTracking().ToListAsync();
                foreach (var lsi in localSalesItems)
                {
                    var lOrderId = GetNullableId(lsi, "SalesOrderId", "OrderId");
                    if (!lOrderId.HasValue || !orderIdMap.TryGetValue(lOrderId.Value, out var rOrderId)) continue;
                    if (remoteSalesItems.Any(r => (GetNullableId(r, "SalesOrderId", "OrderId") ?? 0L) == rOrderId)) continue;

                    var clone = CloneEntity(lsi, "SalesItemId", "Id");
                    SetId(clone, rOrderId, "SalesOrderId", "OrderId");
                    RemapOrNullIfMissing(clone, invIdMap, "InventoryItemId", "ItemId");
                    remoteDb.SalesItems.Add(clone);
                    pushed++;
                }
                await remoteDb.SaveChangesAsync();
                remoteDb.ChangeTracker.Clear();

                var localPayments = await _localDb.Payments.AsNoTracking().ToListAsync();
                var remotePayments = await remoteDb.Payments.AsNoTracking().ToListAsync();
                foreach (var lpay in localPayments)
                {
                    var lBizId = GetNullableId(lpay, "BusinessId");
                    if (businessId.HasValue && lBizId.HasValue && lBizId.Value != businessId.Value) continue;
                    var rBizId = lBizId.HasValue && bizIdMap.TryGetValue(lBizId.Value, out var mb) ? mb : lBizId;
                    if (rBizId.HasValue && remotePayments.Count(r => GetNullableId(r, "BusinessId") == rBizId.Value) >= localPayments.Count(x => GetNullableId(x, "BusinessId") == lBizId.Value))
                        continue;

                    var clone = CloneEntity(lpay, "PaymentId", "Id");
                    RemapCommonFks(clone, bizIdMap, branchIdMap);
                    RemapOrNullIfMissing(clone, orderIdMap, "SalesOrderId", "OrderId");
                    RemapOrNullIfMissing(clone, sessionIdMap, "CashDrawerSessionId", "SessionId");
                    remoteDb.Payments.Add(clone);
                    pushed++;
                }
                await remoteDb.SaveChangesAsync();
                remoteDb.ChangeTracker.Clear();

                var localExpenses = await _localDb.Expenses.AsNoTracking()
                    .Where(e => !businessId.HasValue || e.BusinessId == businessId.Value)
                    .ToListAsync();
                var remoteExpenses = await remoteDb.Expenses.AsNoTracking().ToListAsync();
                foreach (var grp in localExpenses.GroupBy(e => e.BusinessId))
                {
                    if (!bizIdMap.TryGetValue(grp.Key, out var rBizId)) continue;
                    var existingCount = remoteExpenses.Count(r => r.BusinessId == rBizId);
                    foreach (var le in grp.Skip(existingCount))
                    {
                        var clone = CloneEntity(le, "ExpenseId", "Id");
                        clone.BusinessId = rBizId;
                        RemapCommonFks(clone, bizIdMap, branchIdMap);
                        RemapOrNullIfMissing(clone, userIdMap, "UserId", "RecordedByUserId");
                        remoteDb.Expenses.Add(clone);
                        pushed++;
                    }
                }
                await remoteDb.SaveChangesAsync();
                remoteDb.ChangeTracker.Clear();

                // 11. AuditLogs
                var allLogs = await _localDb.AuditLogs.AsNoTracking().ToListAsync();
                var recentLogs = allLogs
                    .OrderByDescending(l => GetId(l, "AuditLogId", "LogId", "Id"))
                    .Take(200)
                    .ToList();

                foreach (var llog in recentLogs)
                {
                    var lBizId = GetNullableId(llog, "BusinessId");
                    if (businessId.HasValue && lBizId.HasValue && lBizId.Value != businessId.Value) continue;

                    var clone = CloneEntity(llog, "AuditLogId", "LogId", "Id");
                    RemapCommonFks(clone, bizIdMap, branchIdMap);
                    RemapOrNullIfMissing(clone, userIdMap, "UserId", "ActorUserId");
                    remoteDb.AuditLogs.Add(clone);
                    pushed++;
                }
                await remoteDb.SaveChangesAsync();
                remoteDb.ChangeTracker.Clear();

                return (true, pushed, $"Synced {pushed} record(s) across all active tables to remote database.");
            }
            catch (Exception ex)
            {
                var detail = ex.InnerException?.Message ?? ex.Message;
                return (false, 0, $"Sync error: {detail}");
            }
        }

        public async Task<(bool Success, int PulledCount, string Message)> PullFromRemoteAsync(long? businessId = null)
        {
            try
            {
                await using var remoteDb = await _remoteFactory.CreateDbContextAsync();
                if (!await remoteDb.Database.CanConnectAsync())
                {
                    return (false, 0, "Remote server is offline. Cannot pull right now.");
                }

                int pulled = 0;

                // 1. Resolve target BusinessId(s)
                var localBusinesses = await _localDb.Businesses.AsNoTracking().ToListAsync();
                var remoteBusinesses = await remoteDb.Businesses.AsNoTracking().ToListAsync();

                var targetBizPairs = new List<(long LocalBizId, long RemoteBizId)>();
                foreach (var lb in localBusinesses)
                {
                    if (businessId.HasValue && lb.BusinessId != businessId.Value) continue;
                    var rb = remoteBusinesses.FirstOrDefault(r => string.Equals(r.BusinessName, lb.BusinessName, StringComparison.OrdinalIgnoreCase))
                             ?? remoteBusinesses.FirstOrDefault(r => r.BusinessId == lb.BusinessId);
                    if (rb != null)
                        targetBizPairs.Add((lb.BusinessId, rb.BusinessId));
                }

                var allowedLocalBizIds = targetBizPairs.Select(x => x.LocalBizId).ToHashSet();
                var allowedRemoteBizIds = targetBizPairs.Select(x => x.RemoteBizId).ToHashSet();
                var remoteToLocalBiz = targetBizPairs.ToDictionary(x => x.RemoteBizId, x => x.LocalBizId);

                // 2. Map Branches (Remote -> Local)
                var localBranches = await _localDb.Branches.AsNoTracking().ToListAsync();
                var remoteBranches = await remoteDb.Branches.AsNoTracking().ToListAsync();
                var remoteToLocalBranch = new Dictionary<long, long>();

                foreach (var rbr in remoteBranches)
                {
                    if (allowedRemoteBizIds.Count > 0 && !allowedRemoteBizIds.Contains(rbr.BusinessId)) continue;
                    if (!remoteToLocalBiz.TryGetValue(rbr.BusinessId, out var lBizId)) continue;

                    var match = localBranches.FirstOrDefault(l => l.BusinessId == lBizId
                        && string.Equals(l.BranchName, rbr.BranchName, StringComparison.OrdinalIgnoreCase));

                    if (match != null)
                    {
                        remoteToLocalBranch[rbr.BranchId] = match.BranchId;
                    }
                    else
                    {
                        var clone = CloneEntity(rbr, "BranchId");
                        clone.BusinessId = lBizId;
                        _localDb.Branches.Add(clone);
                        await _localDb.SaveChangesAsync();
                        remoteToLocalBranch[rbr.BranchId] = clone.BranchId;
                        pulled++;
                    }
                }
                _localDb.ChangeTracker.Clear();

                // 3. Pull InventoryItems (only missing items by name/count per business)
                var localInv = await _localDb.InventoryItems.AsNoTracking().ToListAsync();
                var remoteInv = await remoteDb.InventoryItems.AsNoTracking().ToListAsync();
                foreach (var rItem in remoteInv)
                {
                    var rBizId = GetNullableId(rItem, "BusinessId");
                    if (!rBizId.HasValue || !remoteToLocalBiz.TryGetValue(rBizId.Value, out var lBizId)) continue;

                    var itemName = GetStr(rItem, "ItemName", "Name") ?? "";
                    var exists = !string.IsNullOrWhiteSpace(itemName) && localInv.Any(l =>
                        GetNullableId(l, "BusinessId") == lBizId &&
                        string.Equals(GetStr(l, "ItemName", "Name"), itemName, StringComparison.OrdinalIgnoreCase));

                    if (!exists)
                    {
                        var clone = CloneEntity(rItem, "InventoryItemId", "ItemId", "Id");
                        SetId(clone, lBizId, "BusinessId");
                        RemapOrNullIfMissing(clone, remoteToLocalBranch, "BranchId");
                        _localDb.InventoryItems.Add(clone);
                        pulled++;
                    }
                }
                if (_localDb.ChangeTracker.HasChanges())
                {
                    await _localDb.SaveChangesAsync();
                    _localDb.ChangeTracker.Clear();
                }

                // 4. Pull HarvestRecords (only missing rows per business)
                var localHarvests = await _localDb.HarvestRecords.AsNoTracking().ToListAsync();
                var remoteHarvests = await remoteDb.HarvestRecords.AsNoTracking().ToListAsync();
                foreach (var grp in remoteHarvests.GroupBy(h => h.BusinessId))
                {
                    if (!remoteToLocalBiz.TryGetValue(grp.Key, out var lBizId)) continue;
                    var existingCount = localHarvests.Count(l => l.BusinessId == lBizId);
                    foreach (var rh in grp.Skip(existingCount))
                    {
                        var clone = CloneEntity(rh, "HarvestRecordId", "HarvestId", "Id");
                        clone.BusinessId = lBizId;
                        RemapOrNullIfMissing(clone, remoteToLocalBranch, "BranchId");
                        _localDb.HarvestRecords.Add(clone);
                        pulled++;
                    }
                }
                if (_localDb.ChangeTracker.HasChanges())
                {
                    await _localDb.SaveChangesAsync();
                    _localDb.ChangeTracker.Clear();
                }

                // 5. Pull SalesOrders (only missing orders per mapped branch)
                var localOrders = await _localDb.SalesOrders.AsNoTracking().ToListAsync();
                var remoteOrders = await remoteDb.SalesOrders.AsNoTracking().ToListAsync();
                foreach (var grp in remoteOrders.GroupBy(o => o.BranchId))
                {
                    if (!remoteToLocalBranch.TryGetValue(grp.Key, out var lBrId)) continue;
                    var existingCount = localOrders.Count(l => l.BranchId == lBrId);
                    foreach (var ro in grp.Skip(existingCount))
                    {
                        var clone = CloneEntity(ro, "SalesOrderId", "OrderId", "Id");
                        clone.BranchId = lBrId;
                        RemapOrNullIfMissing(clone, remoteToLocalBiz, "BusinessId");
                        _localDb.SalesOrders.Add(clone);
                        pulled++;
                    }
                }
                if (_localDb.ChangeTracker.HasChanges())
                {
                    await _localDb.SaveChangesAsync();
                    _localDb.ChangeTracker.Clear();
                }

                // 6. Pull Expenses (only missing rows per business)
                var localExpenses = await _localDb.Expenses.AsNoTracking().ToListAsync();
                var remoteExpenses = await remoteDb.Expenses.AsNoTracking().ToListAsync();
                foreach (var grp in remoteExpenses.GroupBy(e => e.BusinessId))
                {
                    if (!remoteToLocalBiz.TryGetValue(grp.Key, out var lBizId)) continue;
                    var existingCount = localExpenses.Count(l => l.BusinessId == lBizId);
                    foreach (var re in grp.Skip(existingCount))
                    {
                        var clone = CloneEntity(re, "ExpenseId", "Id");
                        clone.BusinessId = lBizId;
                        RemapOrNullIfMissing(clone, remoteToLocalBranch, "BranchId");
                        _localDb.Expenses.Add(clone);
                        pulled++;
                    }
                }
                if (_localDb.ChangeTracker.HasChanges())
                {
                    await _localDb.SaveChangesAsync();
                    _localDb.ChangeTracker.Clear();
                }

                return (true, pulled, $"Pulled {pulled} record(s) from remote database to local.");
            }
            catch (Exception ex)
            {
                var detail = ex.InnerException?.Message ?? ex.Message;
                return (false, 0, $"Pull error: {detail}");
            }
        }

        private static void RemapOrNullIfMissing(object entity, Dictionary<long, long> idMap, params string[] propNames)
        {
            foreach (var name in propNames)
            {
                var prop = entity.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop == null || !prop.CanRead || !prop.CanWrite) continue;
                var val = prop.GetValue(entity);
                if (val == null) continue;

                if (long.TryParse(val.ToString(), out var oldId) && idMap.TryGetValue(oldId, out var newId))
                {
                    var targetType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    prop.SetValue(entity, Convert.ChangeType(newId, targetType));
                }
                else if (Nullable.GetUnderlyingType(prop.PropertyType) != null)
                {
                    prop.SetValue(entity, null);
                }
            }
        }

        private static async Task<int> SyncSimpleTableAsync<T>(
            DbContext remoteDb,
            DbSet<T> localSet,
            DbSet<T> remoteSet,
            long? filterBizId,
            Dictionary<long, long> bizIdMap,
            Dictionary<long, long> branchIdMap,
            params string[] keyNames) where T : class, new()
        {
            var items = await localSet.AsNoTracking().ToListAsync();
            int count = 0;
            foreach (var item in items)
            {
                var lBizId = GetNullableId(item, "BusinessId");
                if (filterBizId.HasValue && lBizId.HasValue && lBizId.Value != filterBizId.Value) continue;

                var clone = CloneEntity(item, keyNames);
                RemapCommonFks(clone, bizIdMap, branchIdMap);
                remoteSet.Add(clone);
                count++;
            }
            if (count > 0)
            {
                await remoteDb.SaveChangesAsync();
                remoteDb.ChangeTracker.Clear();
            }
            return count;
        }

        private static async Task<Dictionary<long, long>> SyncMappedTableAsync<T>(
            DbContext remoteDb,
            DbSet<T> localSet,
            DbSet<T> remoteSet,
            long? filterBizId,
            Dictionary<long, long> bizIdMap,
            Dictionary<long, long> branchIdMap,
            params string[] keyNames) where T : class, new()
        {
            var items = await localSet.AsNoTracking().ToListAsync();
            var map = new Dictionary<long, long>();
            var existingRemote = await remoteSet.AsNoTracking().ToListAsync();

            foreach (var item in items)
            {
                var lBizId = GetNullableId(item, "BusinessId");
                if (filterBizId.HasValue && lBizId.HasValue && lBizId.Value != filterBizId.Value) continue;

                var lId = GetId(item, keyNames);
                var nameVal = GetStr(item, "ItemName", "CustomerName", "FullName", "FarmName", "SupplierName", "Name");
                long? rBizId = lBizId.HasValue && bizIdMap.TryGetValue(lBizId.Value, out var mb) ? mb : null;

                T? match = null;
                if (!string.IsNullOrWhiteSpace(nameVal))
                {
                    match = existingRemote.FirstOrDefault(r =>
                        string.Equals(GetStr(r, "ItemName", "CustomerName", "FullName", "FarmName", "SupplierName", "Name"), nameVal, StringComparison.OrdinalIgnoreCase)
                        && (!rBizId.HasValue || GetNullableId(r, "BusinessId") == rBizId.Value));
                }

                if (match != null)
                {
                    map[lId] = GetId(match, keyNames);
                }
                else
                {
                    var clone = CloneEntity(item, keyNames);
                    RemapCommonFks(clone, bizIdMap, branchIdMap);
                    remoteSet.Add(clone);
                    await remoteDb.SaveChangesAsync();
                    map[lId] = GetId(clone, keyNames);
                }
            }

            remoteDb.ChangeTracker.Clear();
            return map;
        }

        private static T CloneEntity<T>(T source, params string[] ignoreProps) where T : class, new()
        {
            var dest = new T();
            var ignore = new HashSet<string>(ignoreProps, StringComparer.OrdinalIgnoreCase);

            // Automatically ignore common identity PK naming patterns (e.g., SaleId, SalesOrderId, ExpenseId, HarvestId)
            var typeName = typeof(T).Name;
            ignore.Add("Id");
            ignore.Add($"{typeName}Id");
            if (typeName.EndsWith("s", StringComparison.OrdinalIgnoreCase))
                ignore.Add($"{typeName[..^1]}Id");

            // Also ignore the first *Id property if it matches EF primary key convention (e.g. SaleId for SalesOrder)
            var firstKeyProp = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(p => p.GetCustomAttributes(true).Any(a => a.GetType().Name == "KeyAttribute"));
            if (firstKeyProp != null)
                ignore.Add(firstKeyProp.Name);

            CopyScalarProps(source, dest, ignore.ToArray());
            return dest;
        }

        private static void CopyScalarProps<T>(T source, T dest, params string[] ignoreProps) where T : class
        {
            var ignore = new HashSet<string>(ignoreProps, StringComparer.OrdinalIgnoreCase);
            foreach (var prop in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || !prop.CanWrite || ignore.Contains(prop.Name)) continue;
                var pType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (pType.IsPrimitive || pType.IsEnum || pType == typeof(string) || pType == typeof(decimal)
                    || pType == typeof(DateTime) || pType == typeof(DateOnly) || pType == typeof(TimeOnly) || pType == typeof(Guid))
                {
                    prop.SetValue(dest, prop.GetValue(source));
                }
            }
        }

        private static void RemapCommonFks(object entity, Dictionary<long, long> bizIdMap, Dictionary<long, long> branchIdMap)
        {
            RemapIfPresent(entity, bizIdMap, "BusinessId");
            RemapIfPresent(entity, branchIdMap, "BranchId");
        }

        private static void RemapIfPresent(object entity, Dictionary<long, long> idMap, params string[] propNames)
        {
            foreach (var name in propNames)
            {
                var prop = entity.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop == null || !prop.CanRead || !prop.CanWrite) continue;
                var val = prop.GetValue(entity);
                if (val != null && long.TryParse(val.ToString(), out var oldId) && idMap.TryGetValue(oldId, out var newId))
                {
                    var targetType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    prop.SetValue(entity, Convert.ChangeType(newId, targetType));
                }
            }
        }

        private static long GetId(object entity, params string[] propNames) => GetNullableId(entity, propNames) ?? 0L;

        private static long? GetNullableId(object entity, params string[] propNames)
        {
            foreach (var name in propNames)
            {
                var prop = entity.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop != null && prop.CanRead)
                {
                    var val = prop.GetValue(entity);
                    if (val != null && long.TryParse(val.ToString(), out var id)) return id;
                }
            }
            return null;
        }

        private static void SetId(object entity, long id, params string[] propNames)
        {
            foreach (var name in propNames)
            {
                var prop = entity.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop != null && prop.CanWrite)
                {
                    var targetType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    prop.SetValue(entity, Convert.ChangeType(id, targetType));
                    return;
                }
            }
        }

        private static string? GetStr(object entity, params string[] propNames)
        {
            foreach (var name in propNames)
            {
                var prop = entity.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop != null && prop.CanRead)
                {
                    var val = prop.GetValue(entity)?.ToString();
                    if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
                }
            }
            return null;
        }
    }
}