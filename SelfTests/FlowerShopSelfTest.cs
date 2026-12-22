using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using DfoGmTool.ServerCore.GameWorld;
using DfoGmTool.ServerCore.Infrastructure;
using DfoGmTool.Services;
using GmPvfLib;
using Microsoft.Data.Sqlite;

namespace DfoGmTool.SelfTests
{
    internal static class FlowerShopSelfTest
    {
        private static int _failures;

        private static void Check(bool condition, string name)
        {
            if (condition)
            {
                Console.WriteLine("PASS " + name);
                return;
            }
            _failures++;
            Console.WriteLine("FAIL " + name);
        }

        private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

        private static bool Ok(object value)
        {
            var json = Json(value);
            return json.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True;
        }

        private static string Err(object value)
        {
            var json = Json(value);
            return json.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString()
                : null;
        }

        private static object BuyFlower(
            GmService gm, int characterId, int itemId, int count, string requestId)
            => gm.PurchaseFlowerShopItem(characterId, itemId, count, requestId);

        private static int FlowerCount(GmService gm, int characterId)
        {
            var json = Json(gm.GetFlowerShop(characterId));
            return json.TryGetProperty("flowerCount", out var value) ? value.GetInt32() : -1;
        }

        internal static int Run(string[] args)
        {
            _failures = 0;
            Console.WriteLine("=== FLOWER SHOP selftest ===");
            var root = Path.Combine(Path.GetTempPath(), "dfogm-flower-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var dbPath = Path.Combine(root, "flower.db");
            try
            {
                var pvfArgIndex = Array.IndexOf(args, "--pvf-path");
                var pvf = pvfArgIndex >= 0 && pvfArgIndex + 1 < args.Length ? args[pvfArgIndex + 1] : null;
                Check(!string.IsNullOrWhiteSpace(pvf) && File.Exists(pvf), "pvf path provided and exists: " + pvf);
                if (string.IsNullOrWhiteSpace(pvf) || !File.Exists(pvf))
                    return 1;

                // PVF 真值: oneadayitemshop.shp 的物品集合 + 每个物品 [need material] 价格
                var pvfShopIds = new HashSet<int>();
                var pvfPrices = new Dictionary<int, int>();
                LoadPvfShopTruth(pvf, pvfShopIds, pvfPrices);
                Check(pvfShopIds.Count == 29, "PVF 2016 flower shop has 29 items: " + pvfShopIds.Count);
                Check(pvfShopIds.Contains(2681594)
                    && pvfPrices.TryGetValue(2681594, out var rareCouponPrice)
                    && rareCouponPrice == 6,
                    "PVF rare avatar coupon is 2681594 at price 6");
                Check(pvfPrices.TryGetValue(490700584, out var recallPrice) && recallPrice == 35,
                    "PVF recall rare avatar set price 35");
                Check(pvfPrices.TryGetValue(490700587, out var plus12Price) && plus12Price == 14,
                    "PVF +12 reinforce coupon price 14");
                Check(pvfPrices.TryGetValue(490700601, out var contractPrice) && contractPrice == 1,
                    "PVF forgotten contract box price 1");
                Check(!pvfShopIds.Contains(490700603) && !pvfShopIds.Contains(490700604)
                    && !pvfShopIds.Contains(490700573),
                    "armor pot / fragment box / invitation itself are not shop items");

                SqliteDatabaseBootstrap.CreateTestDatabase(
                    dbPath,
                    Path.Combine(AppContext.BaseDirectory, "ServerCore", "Sqlite", "item_schema.sql"));
                Seed(dbPath);

                Check(GmConfig.TryCreate(dbPath, pvf, out var config, out var configError),
                    "config loads: " + configError);
                if (config == null)
                    return 1;

                PvfArchiveAccessor.Configure(pvf);
                PvfRuntimeCache.ResetForPvfChange();
                GmService.ResetPvfStaticData();
                var index = new PvfIndexService(pvf);
                index.WarmInBackground();
                var deadline = DateTime.UtcNow.AddSeconds(120);
                while (!index.IsReady && string.IsNullOrWhiteSpace(index.BuildError) && DateTime.UtcNow < deadline)
                    Thread.Sleep(100);
                Check(index.IsReady, "PVF index ready: " + index.BuildError);
                if (!index.IsReady)
                    return 1;

                var gm = new GmService(config, index);
                var serverLog = Path.Combine(root, "server.log");

                // 没有 server.log 时无法检测在线, 必须默认禁止兑换
                var missingLogShop = Json(gm.GetFlowerShop(1));
                Check(Ok(missingLogShop)
                    && !missingLogShop.GetProperty("onlineStatusKnown").GetBoolean()
                    && !missingLogShop.GetProperty("purchaseAllowed").GetBoolean()
                    && missingLogShop.GetProperty("characterOnline").ValueKind == JsonValueKind.False,
                    "missing server.log reports online status unknown and blocks purchase");
                var missingLogBuy = BuyFlower(gm, 1, 490700574, 1, "flower-nolog-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(missingLogBuy)
                    && (Err(missingLogBuy) ?? string.Empty).Contains("无法检测角色在线状态")
                    && FlowerCount(gm, 1) == 0
                    && Scalar(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='gm_flower_orders'") == 0
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == 0,
                    "purchase rejected when online status unknown: " + Err(missingLogBuy));

                // 初始 0 张
                var emptyJson = Json(gm.GetFlowerShop(1));
                Check(Ok(emptyJson) && emptyJson.GetProperty("flowerCount").GetInt32() == 0,
                    "initial flower count 0: " + Err(emptyJson));
                Check(emptyJson.GetProperty("invitationItemId").GetInt32() == 490700573
                    && emptyJson.GetProperty("invitationName").GetString() == "国庆节庆典邀请函",
                    "invitation item id/name resolved");

                // 向角色 1 背包发放 40 张邀请函
                var seed = gm.GiveItem(1, 490700573, 40, null, index,
                    "flower-seed-" + Guid.NewGuid().ToString("N"), "inventory");
                Check(Ok(seed), "seed 40 invitations into bag: " + Err(seed));
                Check(FlowerCount(gm, 1) == 40, "bag flower count 40 after seed");

                // 写入 server.log: 角色 1 在线 -> 自动检测并禁止兑换
                var sessionA = "11111111-1111-1111-1111-111111111111";
                var sessionB = "22222222-2222-2222-2222-222222222222";
                File.WriteAllText(serverLog,
                    "=== DfoServer started 2026-01-01 00:00:00 ===\r\n"
                    + $"[00:00:01.000] [SessionDirectory] Registered characterId=1 session={sessionA} displaced=none\r\n",
                    new System.Text.UTF8Encoding(true));
                var onlineShop = Json(gm.GetFlowerShop(1));
                Check(Ok(onlineShop)
                    && onlineShop.GetProperty("onlineStatusKnown").GetBoolean()
                    && onlineShop.GetProperty("characterOnline").GetBoolean()
                    && !onlineShop.GetProperty("purchaseAllowed").GetBoolean(),
                    "online character detected from server.log and purchase disabled");
                var onlineRejected = BuyFlower(gm, 1, 490700574, 1, "flower-online-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(onlineRejected)
                    && (Err(onlineRejected) ?? string.Empty).Contains("在线")
                    && FlowerCount(gm, 1) == 40
                    && Scalar(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='gm_flower_orders'") == 0
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == 0,
                    "online purchase rejected without deduction/mail/order: " + Err(onlineRejected));

                // 角色返回选角界面: 追加 Unregistered -> 自动恢复可兑换
                File.AppendAllText(serverLog,
                    $"[00:00:05.000] [SessionDirectory] Unregistered characterId=1 session={sessionA}\r\n",
                    new System.Text.UTF8Encoding(false));
                var offlineShop = Json(gm.GetFlowerShop(1));
                Check(Ok(offlineShop)
                    && offlineShop.GetProperty("onlineStatusKnown").GetBoolean()
                    && offlineShop.GetProperty("characterOnline").ValueKind == JsonValueKind.False
                    && offlineShop.GetProperty("purchaseAllowed").GetBoolean()
                    && offlineShop.GetProperty("offlineRequired").GetBoolean(),
                    "unregistered character detected as offline and purchase allowed");

                // 重新登记后再模拟服务端重启重写 server.log(清空会话) -> 离线
                File.AppendAllText(serverLog,
                    $"[00:00:08.000] [SessionDirectory] Registered characterId=1 session={sessionB} displaced=none\r\n",
                    new System.Text.UTF8Encoding(false));
                Check(Json(gm.GetFlowerShop(1)).GetProperty("characterOnline").GetBoolean(),
                    "re-registered character detected online again");
                File.WriteAllText(serverLog,
                    "=== DfoServer started 2026-01-01 00:01:00 ===\r\n",
                    new System.Text.UTF8Encoding(true));
                var restartShop = Json(gm.GetFlowerShop(1));
                Check(restartShop.GetProperty("onlineStatusKnown").GetBoolean()
                    && restartShop.GetProperty("characterOnline").ValueKind == JsonValueKind.False
                    && restartShop.GetProperty("purchaseAllowed").GetBoolean(),
                    "server restart clears online sessions in server.log");

                var shop = Json(gm.GetFlowerShop(1));
                var items = shop.GetProperty("items").EnumerateArray().ToArray();
                Check(items.Length == 29, "api lists 29 items: " + items.Length);
                var mismatches = new List<string>();
                foreach (var item in items)
                {
                    var id = item.GetProperty("itemId").GetInt32();
                    var price = item.GetProperty("price").GetInt32();
                    if (!pvfShopIds.Contains(id))
                        mismatches.Add("extra " + id);
                    else if (!pvfPrices.TryGetValue(id, out var pvfPrice) || pvfPrice != price)
                        mismatches.Add("price " + id + " api=" + price + " pvf=" + pvfPrice);
                    if (string.IsNullOrWhiteSpace(item.GetProperty("name").GetString()))
                        mismatches.Add("empty name " + id);
                }
                foreach (var id in pvfShopIds)
                    if (!items.Any(i => i.GetProperty("itemId").GetInt32() == id))
                        mismatches.Add("missing " + id);
                Check(mismatches.Count == 0, "API item set and prices match PVF exactly: " + string.Join("; ", mismatches));
                Check(items.All(i => i.GetProperty("affordable").GetBoolean()), "all items affordable at 40 invitations");

                // 兑换 1: 490700574 鬼剑士武器罐 ×1 = 5 张
                var req1 = "flower-test-" + Guid.NewGuid().ToString("N");
                var buy1 = BuyFlower(gm, 1, 490700574, 1, req1);
                Check(Ok(buy1), "buy epics weapon pot ok: " + Err(buy1));
                var buy1Json = Json(buy1);
                Check(buy1Json.GetProperty("flowerBefore").GetInt32() == 40
                    && buy1Json.GetProperty("flowerAfter").GetInt32() == 35
                    && buy1Json.GetProperty("totalPrice").GetInt32() == 5
                    && buy1Json.GetProperty("unitPrice").GetInt32() == 5
                    && buy1Json.GetProperty("messageId").GetInt64() > 0
                    && !buy1Json.GetProperty("replayed").GetBoolean(),
                    "buy deducts 5 and returns before/after/message");
                Check(FlowerCount(gm, 1) == 35, "bag flower count 35 after pot");
                Check(Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == 1
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_attachments WHERE item_template_id=490700574 AND item_count=1") == 1,
                    "pot delivered via one mail attachment x1");

                // 重放同一请求编号: 不重复扣/发
                var replay = BuyFlower(gm, 1, 490700574, 1, req1);
                Check(Ok(replay) && Json(replay).GetProperty("replayed").GetBoolean(), "same requestId replayed");
                Check(FlowerCount(gm, 1) == 35
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == 1
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_flower_orders") == 1,
                    "replay is idempotent");
                var conflict = BuyFlower(gm, 1, 490700575, 1, req1);
                Check(!Ok(conflict), "same requestId different item rejected: " + Err(conflict));
                var conflictCount = BuyFlower(gm, 1, 490700574, 2, req1);
                Check(!Ok(conflictCount), "same requestId different count rejected: " + Err(conflictCount));

                // 兑换 2: +10 强化券 ×3 = 9 张 (490700585 price 3)
                var buy2 = BuyFlower(gm, 1, 490700585, 3, "flower-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(buy2) && Json(buy2).GetProperty("totalPrice").GetInt32() == 9
                    && Json(buy2).GetProperty("flowerAfter").GetInt32() == 26
                    && Json(buy2).GetProperty("count").GetInt32() == 3,
                    "buy +10 coupon x3 deducts 9: " + Err(buy2));
                Check(FlowerCount(gm, 1) == 26, "bag flower count 26");
                Check(Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_attachments WHERE item_template_id=490700585 AND item_count=3") == 1,
                    "+10 coupon attachment count 3");

                // 兑换 3: 稀有装扮兑换券 2681594 ×4 = 24 张 (price 6)
                var buy3 = BuyFlower(gm, 1, 2681594, 4, "flower-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(buy3) && Json(buy3).GetProperty("totalPrice").GetInt32() == 24
                    && Json(buy3).GetProperty("flowerAfter").GetInt32() == 2,
                    "buy rare avatar coupon x4 deducts 24: " + Err(buy3));
                Check(FlowerCount(gm, 1) == 2, "bag flower count 2");

                // 不足: 追忆套装 35 张
                var mailsBeforeInsufficient = Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages");
                var ordersBeforeInsufficient = Scalar(dbPath, "SELECT COUNT(*) FROM gm_flower_orders");
                var insufficient = BuyFlower(gm, 1, 490700584, 1, "flower-test-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(insufficient)
                    && (Err(insufficient) ?? string.Empty).Contains("不足")
                    && FlowerCount(gm, 1) == 2
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == mailsBeforeInsufficient
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_flower_orders") == ordersBeforeInsufficient,
                    "insufficient flowers rejected without mail/order: " + Err(insufficient));

                // 非法参数
                Check(!Ok(BuyFlower(gm, 1, 490700603, 1, "flower-test-" + Guid.NewGuid().ToString("N"))),
                    "item 490700603 not in flower shop rejected");
                Check(!Ok(BuyFlower(gm, 1, 490700601, 0, "flower-test-" + Guid.NewGuid().ToString("N"))),
                    "count 0 rejected");
                Check(!Ok(BuyFlower(gm, 1, 490700601, 100, "flower-test-" + Guid.NewGuid().ToString("N"))),
                    "count > 99 rejected");
                Check(Json(gm.GetFlowerShop(1)).GetProperty("items").EnumerateArray()
                    .Single(i => i.GetProperty("itemId").GetInt32() == 490700584)
                    .GetProperty("affordable").ValueKind == JsonValueKind.False,
                    "recall set marked unaffordable at 2 flowers");

                // 角色 2 无邀请函
                Check(FlowerCount(gm, 2) == 0, "character 2 flower count 0");
                var noFlower = BuyFlower(gm, 2, 490700601, 1, "flower-test-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(noFlower) && (Err(noFlower) ?? string.Empty).Contains("不足"),
                    "character 2 purchase rejected: " + Err(noFlower));

                // 事务回滚: 商品邮件写入失败时, 邀请函/邮件/订单全部回滚
                Sql(dbPath, @"CREATE TRIGGER reject_flower_mail BEFORE INSERT ON mailbox_messages
WHEN NEW.idempotency_key LIKE 'gm:flower-rollback%' BEGIN SELECT RAISE(ABORT,'test flower rollback'); END;");
                var flowersBeforeFail = FlowerCount(gm, 1);
                var mailsBeforeFail = Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages");
                var ordersBeforeFail = Scalar(dbPath, "SELECT COUNT(*) FROM gm_flower_orders");
                var failed = BuyFlower(gm, 1, 490700581, 1, "flower-rollback-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(failed), "mail failure returns error: " + Err(failed));
                Check(FlowerCount(gm, 1) == flowersBeforeFail
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == mailsBeforeFail
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_flower_orders") == ordersBeforeFail,
                    "mail failure rolls back flower deduction, mail and order");
                Sql(dbPath, "DROP TRIGGER reject_flower_mail;");

                // 回滚后仍可正常兑换 (490700601 遗忘之契约礼盒 price 1)
                var last = BuyFlower(gm, 1, 490700601, 1, "flower-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(last) && Json(last).GetProperty("flowerAfter").GetInt32() == 1,
                    "purchase still works after rollback: " + Err(last));

                Console.WriteLine(_failures == 0
                    ? "FlowerShopSelfTest OK"
                    : "FlowerShopSelfTest FAIL: " + _failures);
                return _failures == 0 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FlowerShopSelfTest EXCEPTION: " + ex);
                return 1;
            }
            finally
            {
                try
                {
                    SqliteConnection.ClearAllPools();
                    if (Directory.Exists(root))
                        Directory.Delete(root, true);
                }
                catch
                {
                    // best effort cleanup
                }
            }
        }

        private static void LoadPvfShopTruth(string pvfPath, HashSet<int> shopIds, Dictionary<int, int> prices)
        {
            using var archive = PvfArchive.Open(pvfPath);
            var shopText = archive.GetFileContent("itemshop/oneadayitemshop.shp");
            var inBlock = false;
            foreach (var rawLine in shopText.Replace("\r", "").Split('\n'))
            {
                var line = rawLine.Trim();
                if (string.Equals(line, "[one a day item]", StringComparison.OrdinalIgnoreCase))
                {
                    inBlock = true;
                    continue;
                }
                if (string.Equals(line, "[/one a day item]", StringComparison.OrdinalIgnoreCase))
                {
                    inBlock = false;
                    continue;
                }
                if (!inBlock)
                    continue;
                foreach (var token in line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(token, out var id))
                        shopIds.Add(id);
            }

            var lstRegex = new Regex(@"(\d+)\s+`([^`]+)`");
            var pathById = new Dictionary<int, string>();
            var stackList = archive.GetFileContent("stackable/stackable.lst");
            foreach (Match match in lstRegex.Matches(stackList))
            {
                if (!int.TryParse(match.Groups[1].Value, out var id) || !shopIds.Contains(id))
                    continue;
                pathById[id] = "stackable/" + match.Groups[2].Value.Replace('\\', '/');
            }
            var needRegex = new Regex(@"\[need material\]\s*(\d+)\s+(\d+)");
            foreach (var pair in pathById)
            {
                var content = archive.GetFileContent(pair.Value);
                var match = needRegex.Match(content);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var needItemId)
                    && needItemId == 490700573 && int.TryParse(match.Groups[2].Value, out var price))
                {
                    prices[pair.Key] = price;
                }
            }
        }

        private static void Seed(string dbPath)
        {
            Sql(dbPath, @"
INSERT INTO accounts(account_id,m_id,password_hash,cera) VALUES
(1,'flower-account-1','',100000),
(2,'flower-account-2','',100000);
INSERT INTO characters(character_id,account_id,name,job,grow_type,level,exp,slot_index) VALUES
(1,1,'FlowerSword',0,0,1,0,0),
(2,1,'FlowerLancer',13,0,1,0,1),
(3,2,'FlowerMage',8,0,1,0,2);");
        }

        private static void Sql(string dbPath, string sql)
        {
            using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        private static long Scalar(string dbPath, string sql)
        {
            using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            var value = command.ExecuteScalar();
            if (value == null || value == DBNull.Value)
                return 0;
            return Convert.ToInt64(value);
        }
    }
}
