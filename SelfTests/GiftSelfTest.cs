using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using DfoGmTool.ServerCore.GameWorld;
using DfoGmTool.ServerCore.Infrastructure;
using DfoGmTool.Services;
using Microsoft.Data.Sqlite;

namespace DfoGmTool.SelfTests
{
    internal static class GiftSelfTest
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

        internal static int Run(string[] args)
        {
            _failures = 0;
            Console.WriteLine("=== GIFT selftest ===");
            var root = Path.Combine(Path.GetTempPath(), "dfogm-gift-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var dbPath = Path.Combine(root, "gift.db");
            try
            {
                var pvfArgIndex = Array.IndexOf(args, "--pvf-path");
                var pvf = pvfArgIndex >= 0 && pvfArgIndex + 1 < args.Length ? args[pvfArgIndex + 1] : null;
                Check(!string.IsNullOrWhiteSpace(pvf) && File.Exists(pvf), "pvf path provided and exists: " + pvf);
                if (string.IsNullOrWhiteSpace(pvf) || !File.Exists(pvf))
                    return 1;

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

                // 在线检测: 缺少 server.log 时状态未知并禁止购买
                var missingLogOverview = Json(gm.GetGifts(1));
                Check(Ok(missingLogOverview)
                    && !missingLogOverview.GetProperty("onlineStatusKnown").GetBoolean()
                    && !missingLogOverview.GetProperty("purchaseAllowed").GetBoolean()
                    && missingLogOverview.GetProperty("characterOnline").ValueKind == JsonValueKind.False,
                    "missing server.log reports online status unknown and blocks gift purchase");
                var missingLogBuy = gm.PurchaseGift(
                    1, "spring_wending", 1, "gift-nolog-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(missingLogBuy)
                    && (Err(missingLogBuy) ?? string.Empty).Contains("无法检测角色在线状态")
                    && Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == 200000
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == 0
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_orders") == 0,
                    "gift purchase rejected when online status unknown: " + Err(missingLogBuy));

                // 日志缺少 DfoServer 启动标记时同样按未知处理
                File.WriteAllText(serverLog,
                    "[00:00:00.500] [SessionDirectory] Registered characterId=1 session=aaaaaaaa-1111-1111-1111-111111111111 displaced=none\r\n",
                    new System.Text.UTF8Encoding(false));
                var noMarkerOverview = Json(gm.GetGifts(1));
                Check(Ok(noMarkerOverview)
                    && !noMarkerOverview.GetProperty("onlineStatusKnown").GetBoolean()
                    && !noMarkerOverview.GetProperty("purchaseAllowed").GetBoolean(),
                    "server.log without DfoServer started marker reports unknown");
                var noMarkerBuy = gm.PurchaseGift(
                    1, "spring_wending", 1, "gift-nomarker-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(noMarkerBuy)
                    && (Err(noMarkerBuy) ?? string.Empty).Contains("无法检测角色在线状态"),
                    "gift purchase rejected without server start marker: " + Err(noMarkerBuy));

                // 正常 server.log: 启动标记后无会话 -> 离线可购买
                File.WriteAllText(serverLog,
                    "=== DfoServer started 2026-01-01 00:00:00 ===\r\n",
                    new System.Text.UTF8Encoding(true));

                // 索引: 2016 礼包内容物预览 + booster 内容物
                var wendingContents = index.ResolvePackageContents(10008840);
                Check(wendingContents != null && wendingContents.Count > 10,
                    "wending package content index resolved: " + (wendingContents?.Count ?? 0));
                Check(wendingContents != null && wendingContents.Any(c => !string.IsNullOrEmpty(c.Name)),
                    "package content names resolved");
                var xiaRiContents = index.ResolvePackageContents(490700258);
                Check(xiaRiContents != null && xiaRiContents.Any(c => c.ItemId == 490700181 && c.Count == 1),
                    "shengqing package contains 490700181");
                var boosterContents = index.ResolvePackageContents(10008753);
                Check(boosterContents != null && boosterContents.Any(c => c.ItemId == 10008762 && c.Count == 1),
                    "spring bonus booster content resolved");
                var selectionContents = index.ResolvePackageContents(10008773);
                Check(selectionContents != null && selectionContents.Any(c => c.ItemId == 10008782),
                    "booster selection content resolved");

                // 角色 1: 账号 1 鬼剑士/黑暗武士(Lv1), 点券 200000
                var overview = gm.GetGifts(1);
                Check(Ok(overview), "GetGifts ok: " + Err(overview));
                var overviewJson = Json(overview);
                Check(overviewJson.GetProperty("cera").GetInt32() == 200000, "overview cera 200000");
                Check(overviewJson.GetProperty("onlineStatusKnown").GetBoolean()
                    && overviewJson.GetProperty("characterOnline").ValueKind == JsonValueKind.False
                    && overviewJson.GetProperty("purchaseAllowed").GetBoolean()
                    && overviewJson.GetProperty("offlineRequired").GetBoolean(),
                    "server.log with start marker and no session reports offline and purchase allowed");
                var families = overviewJson.GetProperty("families");
                Check(families.GetArrayLength() == 9, "9 gift families returned");
                JsonElement Family(string key)
                {
                    foreach (var family in families.EnumerateArray())
                        if (family.GetProperty("key").GetString() == key)
                            return family;
                    throw new InvalidOperationException("family not found: " + key);
                }
                JsonElement[] Variants(string key)
                    => Family(key).GetProperty("variants").EnumerateArray().ToArray();
                int[] Prices(string key) => Variants(key).Select(v => v.GetProperty("price").GetInt32()).ToArray();
                int[] Tiers(string key) => Variants(key).Select(v => v.GetProperty("tier").GetInt32()).ToArray();
                int[] IncludedCouponIds(string key) => Variants(key)
                    .SelectMany(v => v.GetProperty("includedCoupons").EnumerateArray())
                    .Select(c => c.GetProperty("itemId").GetInt32())
                    .Distinct()
                    .ToArray();

                // 优惠券规则: 4 张券, 初始主背包均无券
                var couponList = overviewJson.GetProperty("coupons").EnumerateArray().ToArray();
                Check(couponList.Length == 4
                    && couponList.All(c => c.GetProperty("ownedCount").GetInt32() == 0)
                    && couponList.All(c => c.GetProperty("discountPercent").GetInt32() == 10),
                    "overview lists 4 gift coupons with 0 owned and 10% discount");
                Check(couponList.Single(c => c.GetProperty("itemId").GetInt32() == 10008774)
                        .GetProperty("applicableFamilyKeys").EnumerateArray()
                        .Select(k => k.GetString()).OrderBy(k => k).SequenceEqual(new[] { "may_dream", "may_elegant" })
                    && couponList.Single(c => c.GetProperty("itemId").GetInt32() == 490700082)
                        .GetProperty("applicableFamilyKeys").EnumerateArray()
                        .Select(k => k.GetString()).OrderBy(k => k).SequenceEqual(new[] { "summer_shengqing", "summer_sunny" })
                    && couponList.Single(c => c.GetProperty("itemId").GetInt32() == 490700194)
                        .GetProperty("applicableFamilyKeys").EnumerateArray()
                        .Select(k => k.GetString()).SequenceEqual(new[] { "national_hero" })
                    && couponList.Single(c => c.GetProperty("itemId").GetInt32() == 490700602)
                        .GetProperty("applicableFamilyKeys").GetArrayLength() == 0
                    && couponList.Single(c => c.GetProperty("itemId").GetInt32() == 490700602)
                        .GetProperty("hasApplicableTarget").ValueKind == JsonValueKind.False,
                    "coupon applicable family rules match PVF");
                Check(string.Join(",", IncludedCouponIds("spring_wending")) == "10008774"
                    && string.Join(",", IncludedCouponIds("may_dream")) == "490700082"
                    && string.Join(",", IncludedCouponIds("summer_shengqing")) == "490700194"
                    && string.Join(",", IncludedCouponIds("national_hero")) == "490700602",
                    "package included coupons: wending/dream/shengqing/hero");
                Check(IncludedCouponIds("spring_qunxiong").Length == 0
                    && IncludedCouponIds("may_elegant").Length == 0
                    && IncludedCouponIds("summer_sunny").Length == 0
                    && IncludedCouponIds("samba").Length == 0
                    && IncludedCouponIds("national_knight").Length == 0,
                    "families without included coupons report empty list");

                var wending = Family("spring_wending");
                Check(wending.GetProperty("available").GetBoolean(), "spring_wending available for swordman");
                Check(string.Join(",", Tiers("spring_wending")) == "1,2,3,4", "wending tiers 1-4");
                Check(Prices("spring_wending").All(p => p == 39900), "wending price 39900");
                Check(Variants("spring_wending")[0].GetProperty("itemId").GetInt32() == 10008840, "wending tier1 item 10008840");
                Check(string.Join(",", Tiers("spring_qunxiong")) == "1,2,3,4", "qunxiong tiers 1-4");
                Check(Prices("spring_qunxiong").All(p => p == 19900), "qunxiong price 19900");
                Check(string.Join(",", Tiers("may_dream")) == "1,2", "dream tiers 1-2");
                Check(Prices("may_dream").All(p => p == 26800), "dream price 26800");
                Check(string.Join(",", Tiers("may_elegant")) == "1,2", "elegant tiers 1-2");
                Check(Prices("may_elegant").All(p => p == 19800), "elegant price 19800");
                Check(string.Join(",", Tiers("summer_shengqing")) == "1,2,3,4", "shengqing tiers 1-4");
                Check(Prices("summer_shengqing").All(p => p == 28800), "shengqing price 28800");
                Check(string.Join(",", Tiers("summer_sunny")) == "1,2,3,4", "sunny tiers 1-4");
                Check(Prices("summer_sunny").All(p => p == 19800), "sunny price 19800");
                Check(string.Join(",", Tiers("samba")) == "1,2,3", "samba tiers 1-3");
                Check(Prices("samba").All(p => p == 18800), "samba price 18800");
                Check(string.Join(",", Tiers("national_hero")) == "1,2,3,4", "hero tiers 1-4");
                Check(Prices("national_hero").All(p => p == 33800), "hero price 33800");
                Check(string.Join(",", Tiers("national_knight")) == "1,2,3,4", "knight tiers 1-4");
                Check(Prices("national_knight").All(p => p == 19900), "knight price 19900");
                Check(Variants("spring_wending")[0].GetProperty("contents").GetArrayLength() > 10,
                    "wending variant includes package contents preview");
                var wendingMulti = wending.GetProperty("multiBuy");
                Check(wendingMulti.GetProperty("enabled").GetBoolean()
                    && wendingMulti.GetProperty("rules").GetArrayLength() == 10
                    && wendingMulti.GetProperty("next").GetProperty("threshold").GetInt32() == 2,
                    "wending multibuy 10 rules, next at 2");
                var heroMulti = Family("national_hero").GetProperty("multiBuy");
                Check(heroMulti.GetProperty("kind").GetString() == "invitations"
                    && heroMulti.GetProperty("invitationCount").GetInt32() == 0,
                    "hero invitation multibuy info");

                // 角色 2: 同账号 1 魔枪士
                var mgOverview = Json(gm.GetGifts(2));
                JsonElement MgFamily(string key)
                {
                    foreach (var family in mgOverview.GetProperty("families").EnumerateArray())
                        if (family.GetProperty("key").GetString() == key)
                            return family;
                    throw new InvalidOperationException(key);
                }
                var mgWending = MgFamily("spring_wending");
                var mgVariants = mgWending.GetProperty("variants").EnumerateArray().ToArray();
                Check(mgVariants.Length == 1
                    && mgVariants[0].GetProperty("tier").GetInt32() == 0
                    && mgVariants[0].GetProperty("itemId").GetInt32() == 10008884
                    && mgVariants[0].GetProperty("price").GetInt32() == 34900,
                    "lancer wending special item 10008884 price 34900");
                Check(!MgFamily("may_dream").GetProperty("available").GetBoolean()
                    && !MgFamily("may_elegant").GetProperty("available").GetBoolean()
                    && !MgFamily("spring_qunxiong").GetProperty("available").GetBoolean(),
                    "lancer lacks dream/elegant/qunxiong");
                Check(MgFamily("samba").GetProperty("available").GetBoolean()
                    && MgFamily("summer_sunny").GetProperty("available").GetBoolean(),
                    "lancer has samba/sunny");

                // 角色 3: 同账号 1 男法师 (8)
                var mageOverview = Json(gm.GetGifts(3));
                Check(mageOverview.GetProperty("families").EnumerateArray()
                    .Any(f => f.GetProperty("key").GetString() == "spring_wending"
                        && f.GetProperty("available").GetBoolean()
                        && f.GetProperty("variants").GetArrayLength() == 4),
                    "male mage matched to 男法师 packages");

                // 在线检测: 角色 1 进入世界 -> 自动检测在线并禁止购买; 返回选角界面 -> 恢复可购买
                var onlineSession = "33333333-3333-3333-3333-333333333333";
                File.AppendAllText(serverLog,
                    "[00:00:01.000] [SessionDirectory] Registered characterId=1 session=" + onlineSession + " displaced=none\r\n",
                    new System.Text.UTF8Encoding(false));
                var onlineOverview = Json(gm.GetGifts(1));
                Check(Ok(onlineOverview)
                    && onlineOverview.GetProperty("onlineStatusKnown").GetBoolean()
                    && onlineOverview.GetProperty("characterOnline").GetBoolean()
                    && !onlineOverview.GetProperty("purchaseAllowed").GetBoolean(),
                    "online character detected from server.log and gift purchase disabled");
                var onlineBuy = gm.PurchaseGift(
                    1, "spring_wending", 1, "gift-online-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(onlineBuy)
                    && (Err(onlineBuy) ?? string.Empty).Contains("在线")
                    && Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == 200000
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_orders") == 0
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == 0,
                    "online gift purchase rejected without deduction/order/mail: " + Err(onlineBuy));
                File.AppendAllText(serverLog,
                    "[00:00:05.000] [SessionDirectory] Unregistered characterId=1 session=" + onlineSession + "\r\n",
                    new System.Text.UTF8Encoding(false));
                var offlineOverview = Json(gm.GetGifts(1));
                Check(Ok(offlineOverview)
                    && offlineOverview.GetProperty("onlineStatusKnown").GetBoolean()
                    && offlineOverview.GetProperty("characterOnline").ValueKind == JsonValueKind.False
                    && offlineOverview.GetProperty("purchaseAllowed").GetBoolean(),
                    "unregistered character reported offline and gift purchase allowed again");

                // 购买 1: 角色 1 问鼎天下 颜色 1
                var req1 = "gift-test-" + Guid.NewGuid().ToString("N");
                var buy1 = gm.PurchaseGift(1, "spring_wending", 1, req1);
                Check(Ok(buy1), "purchase spring_wending tier1 ok: " + Err(buy1));
                var buy1Json = Json(buy1);
                Check(buy1Json.GetProperty("price").GetInt32() == 39900
                    && buy1Json.GetProperty("itemId").GetInt32() == 10008840
                    && buy1Json.GetProperty("ceraBefore").GetInt32() == 200000
                    && buy1Json.GetProperty("ceraAfter").GetInt32() == 160100
                    && buy1Json.GetProperty("countBefore").GetInt32() == 0
                    && buy1Json.GetProperty("countAfter").GetInt32() == 1
                    && buy1Json.GetProperty("bonuses").GetArrayLength() == 0,
                    "first purchase deducts 39900, count=1, no bonus");
                Check(Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == 160100, "db cera 160100");
                Check(Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == 1, "one package mail sent");
                Check(Scalar(dbPath, "SELECT item_template_id FROM mailbox_attachments") == 10008840
                    && Scalar(dbPath, "SELECT item_count FROM mailbox_attachments") == 1,
                    "package attachment is whole package item x1");
                Check(Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_attachments WHERE item_template_id=10008840 AND item_count=1") == 1,
                    "package not split");

                // 重放同一请求: 不重复扣费/发奖/计数
                var replay1 = gm.PurchaseGift(1, "spring_wending", 1, req1);
                Check(Ok(replay1) && Json(replay1).GetProperty("replayed").GetBoolean(),
                    "same requestId replayed");
                Check(Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == 160100
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == 1
                    && Scalar(dbPath, "SELECT count FROM gm_gift_purchases WHERE account_id=1 AND family_key='spring_wending'") == 1,
                    "replay is idempotent");
                var conflict = gm.PurchaseGift(1, "spring_wending", 2, req1);
                Check(!Ok(conflict), "same requestId different tier rejected: " + Err(conflict));

                // 购买 2: 同角色第 2 套 → 二重礼盒 10008753 独立邮件
                var req2 = "gift-test-" + Guid.NewGuid().ToString("N");
                var buy2 = gm.PurchaseGift(1, "spring_wending", 2, req2);
                Check(Ok(buy2), "purchase second set ok: " + Err(buy2));
                var buy2Json = Json(buy2);
                Check(buy2Json.GetProperty("countAfter").GetInt32() == 2
                    && buy2Json.GetProperty("ceraAfter").GetInt32() == 120200
                    && buy2Json.GetProperty("bonuses").GetArrayLength() == 1
                    && buy2Json.GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 10008753
                    && buy2Json.GetProperty("packageMessageId").GetInt64() != buy2Json.GetProperty("bonusMessageIds")[0].GetInt64(),
                    "second set triggers bonus 10008753 in separate mail");
                Check(Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == 3
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_attachments WHERE item_template_id=10008753 AND item_count=1") == 1,
                    "package + bonus mails stored");

                // 购买 3: 同账号另一角色(魔枪士) 专属包 34900, 累计第 3 套 → 三重礼盒 10008754
                var req3 = "gift-test-" + Guid.NewGuid().ToString("N");
                var buy3 = gm.PurchaseGift(2, "spring_wending", 0, req3);
                Check(Ok(buy3), "lancer special purchase ok: " + Err(buy3));
                var buy3Json = Json(buy3);
                Check(buy3Json.GetProperty("price").GetInt32() == 34900
                    && buy3Json.GetProperty("itemId").GetInt32() == 10008884
                    && buy3Json.GetProperty("countBefore").GetInt32() == 2
                    && buy3Json.GetProperty("countAfter").GetInt32() == 3
                    && buy3Json.GetProperty("ceraAfter").GetInt32() == 85300
                    && buy3Json.GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 10008754,
                    "account-wide count accumulates across characters, lancer price 34900, bonus 10008754");
                Check(Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == 5,
                    "lancer package + bonus mails sent");
                Check(Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages WHERE receiver_character_id=2") == 2,
                    "lancer mails addressed to character 2");

                // 颜色/档位校验: 魔枪士不能买颜色1
                var badTier = gm.PurchaseGift(2, "spring_wending", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(badTier), "lancer tier 1 rejected: " + Err(badTier));

                // 用花篮的国庆英雄诗篇: 数量与邀请函数量显示
                var heroBuy = gm.PurchaseGift(1, "national_hero", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(heroBuy) && Json(heroBuy).GetProperty("price").GetInt32() == 33800
                    && Json(heroBuy).GetProperty("bonuses").GetArrayLength() == 0,
                    "national hero purchase 33800, no fixed bonus mail");
                var afterHero = Json(gm.GetGifts(1));
                Check(afterHero.GetProperty("cera").GetInt32() == 51500
                    && afterHero.GetProperty("families").EnumerateArray()
                        .Single(f => f.GetProperty("key").GetString() == "national_hero")
                        .GetProperty("multiBuy").GetProperty("invitationCount").GetInt32() == 5,
                    "hero invitation count 5 for one set");

                // 角色 4: 账号 2 魔枪士, 点券 0
                var poor = gm.PurchaseGift(4, "samba", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(poor) && (Err(poor) ?? string.Empty).Contains("点券不足"),
                    "insufficient cera rejected: " + Err(poor));
                var poorUnavailable = gm.PurchaseGift(4, "may_dream", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(poorUnavailable), "unavailable family rejected: " + Err(poorUnavailable));
                var mailsBefore = Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages");
                Check(mailsBefore == 6
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_purchases WHERE account_id=2") == 0,
                    "failed purchases leave no mail/count");

                // 重置: 账号 1 重置 spring_wending 计数
                var reset = gm.ResetGifts(1, "spring_wending");
                Check(Ok(reset) && Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_purchases WHERE account_id=1 AND family_key='spring_wending'") == 0
                    && Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == 51500,
                    "reset clears family count without refund");
                var afterReset = Json(gm.GetGifts(1));
                Check(afterReset.GetProperty("families").EnumerateArray()
                    .Single(f => f.GetProperty("key").GetString() == "spring_wending")
                    .GetProperty("count").GetInt32() == 0,
                    "count shows 0 after reset");
                var replayAfterReset = gm.PurchaseGift(1, "spring_wending", 1, req1);
                Check(Ok(replayAfterReset) && Json(replayAfterReset).GetProperty("replayed").GetBoolean()
                    && Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == 51500
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_purchases WHERE account_id=1 AND family_key='spring_wending'") == 0,
                    "replay after reset still idempotent and does not revive count");
                var resetAll = gm.ResetGifts(1, null);
                Check(Ok(resetAll) && Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_purchases WHERE account_id=1") == 0,
                    "reset all clears every family count");

                // 高门槛多买多送: 春节 10 套/11 套起循环, 五一 5 套起循环, 夏日 5 套起循环
                Sql(dbPath, "UPDATE accounts SET cera=5000000 WHERE account_id=1");
                Sql(dbPath, "INSERT INTO gm_gift_purchases(account_id,family_key,count,updated_at) VALUES(1,'spring_wending',9,0)");
                var tenth = gm.PurchaseGift(1, "spring_wending", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(tenth) && Json(tenth).GetProperty("countAfter").GetInt32() == 10
                    && Json(tenth).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 10008761,
                    "10th set gives 10008761");
                var eleventh = gm.PurchaseGift(1, "spring_wending", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(eleventh) && Json(eleventh).GetProperty("countAfter").GetInt32() == 11
                    && Json(eleventh).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 10008773,
                    "11th set gives 10008773");
                var twelfth = gm.PurchaseGift(1, "spring_wending", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(twelfth) && Json(twelfth).GetProperty("countAfter").GetInt32() == 12
                    && Json(twelfth).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 10008773,
                    "12th set repeats 10008773");

                Sql(dbPath, "INSERT INTO gm_gift_purchases(account_id,family_key,count,updated_at) VALUES(1,'may_dream',1,0)");
                var dream2 = gm.PurchaseGift(1, "may_dream", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(dream2) && Json(dream2).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 490700087,
                    "dream 2nd set gives 490700087");
                var dream3 = gm.PurchaseGift(1, "may_dream", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(dream3) && Json(dream3).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 490700088,
                    "dream 3rd set gives 490700088");
                var dream4 = gm.PurchaseGift(1, "may_dream", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(dream4) && Json(dream4).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 490700089,
                    "dream 4th set gives 490700089");
                var dream5 = gm.PurchaseGift(1, "may_dream", 2, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(dream5) && Json(dream5).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 490700090,
                    "dream 5th set gives 490700090");
                var dream6 = gm.PurchaseGift(1, "may_dream", 2, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(dream6) && Json(dream6).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 490700090,
                    "dream 6th set repeats 490700090");

                Sql(dbPath, "INSERT INTO gm_gift_purchases(account_id,family_key,count,updated_at) VALUES(1,'summer_shengqing',1,0)");
                var summer2 = gm.PurchaseGift(1, "summer_shengqing", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(summer2) && Json(summer2).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 490700203,
                    "summer 2nd set gives 490700203");
                var summer3 = gm.PurchaseGift(1, "summer_shengqing", 2, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(summer3) && Json(summer3).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 490700204,
                    "summer 3rd set gives 490700204");
                var summer4 = gm.PurchaseGift(1, "summer_shengqing", 3, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(summer4) && Json(summer4).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 490700205,
                    "summer 4th set gives 490700205");
                var summer5 = gm.PurchaseGift(1, "summer_shengqing", 4, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(summer5) && Json(summer5).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 490700186,
                    "summer 5th set gives 490700186");
                var summer6 = gm.PurchaseGift(1, "summer_shengqing", 1, "gift-test-" + Guid.NewGuid().ToString("N"));
                Check(Ok(summer6) && Json(summer6).GetProperty("bonuses")[0].GetProperty("itemId").GetInt32() == 490700186,
                    "summer 6th set repeats 490700186");

                // 事务回滚: 奖励邮件写入失败时, 点券/累计/礼包本体邮件/订单全部回滚
                var ceraBeforeFail = Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1");
                var mailsBeforeFail = Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages");
                var ordersBeforeFail = Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_orders");
                var countBeforeFail = Scalar(dbPath, "SELECT count FROM gm_gift_purchases WHERE account_id=1 AND family_key='spring_wending'");
                Sql(dbPath, @"CREATE TRIGGER reject_gift_bonus BEFORE INSERT ON mailbox_messages
WHEN NEW.idempotency_key LIKE 'gm:gift-rollback%:b0' BEGIN SELECT RAISE(ABORT,'test bonus rollback'); END;");
                var failed = gm.PurchaseGift(1, "spring_wending", 1, "gift-rollback-" + Guid.NewGuid().ToString("N"));
                Check(!Ok(failed), "bonus mail failure returns error: " + Err(failed));
                Check(Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == ceraBeforeFail
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == mailsBeforeFail
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_orders") == ordersBeforeFail
                    && Scalar(dbPath, "SELECT count FROM gm_gift_purchases WHERE account_id=1 AND family_key='spring_wending'") == countBeforeFail,
                    "bonus failure rolls back cera, count, package mail and order");
                Sql(dbPath, "DROP TRIGGER reject_gift_bonus;");

                // ===== 礼包优惠券: 读取主背包 / 询问式折扣结算 / 扣券 / 幂等 / 回滚 / 赠券规则 =====
                Sql(dbPath, "UPDATE accounts SET cera=1000000 WHERE account_id=1");
                Sql(dbPath, "DELETE FROM gm_gift_purchases WHERE account_id=1 AND family_key IN ('may_elegant','summer_shengqing','national_hero');");
                var couponSeedIds = new[] { 10008774, 490700082, 490700194, 490700602 };
                var couponSeedCounts = new[] { 2, 1, 1, 1 };
                for (var ci = 0; ci < couponSeedIds.Length; ci++)
                {
                    var seedCoupon = gm.GiveItem(
                        1,
                        couponSeedIds[ci],
                        couponSeedCounts[ci],
                        null,
                        index,
                        "gift-coupon-seed-" + couponSeedIds[ci].ToString() + "-" + Guid.NewGuid().ToString("N"),
                        "inventory");
                    Check(Ok(seedCoupon), "seed coupon " + couponSeedIds[ci] + " into main inventory: " + Err(seedCoupon));
                }
                int OwnedCoupon(int itemId) => Json(gm.GetGifts(1))
                    .GetProperty("coupons")
                    .EnumerateArray()
                    .Single(c => c.GetProperty("itemId").GetInt32() == itemId)
                    .GetProperty("ownedCount")
                    .GetInt32();
                Check(OwnedCoupon(10008774) == 2
                    && OwnedCoupon(490700082) == 1
                    && OwnedCoupon(490700194) == 1
                    && OwnedCoupon(490700602) == 1,
                    "GetGifts reports coupons read from character main inventory");

                // 不用券: 原价结算且不扣券
                var ceraPlainBefore = Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1");
                var plainReq = "gift-couponplain-" + Guid.NewGuid().ToString("N");
                var plainBuy = gm.PurchaseGift(1, "may_elegant", 1, plainReq);
                Check(Ok(plainBuy), "purchase may_elegant without coupon ok: " + Err(plainBuy));
                var plainBuyJson = Json(plainBuy);
                Check(plainBuyJson.GetProperty("originalPrice").GetInt32() == 19800
                    && plainBuyJson.GetProperty("discountAmount").GetInt32() == 0
                    && plainBuyJson.GetProperty("price").GetInt32() == 19800
                    && plainBuyJson.GetProperty("couponUsed").ValueKind == JsonValueKind.False
                    && plainBuyJson.GetProperty("couponItemId").ValueKind == JsonValueKind.Null
                    && Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == ceraPlainBefore - 19800
                    && OwnedCoupon(10008774) == 2,
                    "purchase without coupon charges full price and keeps coupons");
                Check(Scalar(dbPath, "SELECT price FROM gm_gift_orders WHERE request_id='" + plainReq + "'") == 19800
                    && Scalar(dbPath, "SELECT original_price FROM gm_gift_orders WHERE request_id='" + plainReq + "'") == 19800
                    && Scalar(dbPath, "SELECT discount_amount FROM gm_gift_orders WHERE request_id='" + plainReq + "'") == 0
                    && Scalar(dbPath, "SELECT coupon_item_id FROM gm_gift_orders WHERE request_id='" + plainReq + "'") == 0,
                    "plain gift order records original/discount/coupon audit columns");
                Check(Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_attachments WHERE item_template_id=10008774") == 0,
                    "plain gift package does not grant coupon separately");

                // 使用 10008774 购买 may_elegant: 9 折, 扣券 1 张
                Sql(dbPath, "DELETE FROM gm_gift_purchases WHERE account_id=1 AND family_key='may_elegant';");
                var ceraUseBefore = Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1");
                var mailsUseBefore = Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages");
                var couponReq = "gift-couponuse-" + Guid.NewGuid().ToString("N");
                var couponBuy = gm.PurchaseGift(1, "may_elegant", 1, couponReq, true, 10008774);
                Check(Ok(couponBuy), "purchase may_elegant with coupon 10008774 ok: " + Err(couponBuy));
                var couponBuyJson = Json(couponBuy);
                Check(couponBuyJson.GetProperty("originalPrice").GetInt32() == 19800
                    && couponBuyJson.GetProperty("discountAmount").GetInt32() == 1980
                    && couponBuyJson.GetProperty("price").GetInt32() == 17820
                    && couponBuyJson.GetProperty("couponUsed").GetBoolean()
                    && couponBuyJson.GetProperty("couponItemId").GetInt32() == 10008774
                    && couponBuyJson.GetProperty("couponDiscountPercent").GetInt32() == 10
                    && !string.IsNullOrWhiteSpace(couponBuyJson.GetProperty("couponName").GetString())
                    && couponBuyJson.GetProperty("couponCountBefore").GetInt32() == 2
                    && couponBuyJson.GetProperty("couponCountAfter").GetInt32() == 1
                    && couponBuyJson.GetProperty("includedCoupons").GetArrayLength() == 0,
                    "coupon 10008774 gives 10% off (19800 -> 17820) and consumes one coupon");
                Check(Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == ceraUseBefore - 17820
                    && OwnedCoupon(10008774) == 1
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == mailsUseBefore + 1,
                    "coupon purchase deducts discounted cera, removes coupon from main inventory, sends package mail");
                Check(Scalar(dbPath, "SELECT price FROM gm_gift_orders WHERE request_id='" + couponReq + "'") == 17820
                    && Scalar(dbPath, "SELECT original_price FROM gm_gift_orders WHERE request_id='" + couponReq + "'") == 19800
                    && Scalar(dbPath, "SELECT discount_amount FROM gm_gift_orders WHERE request_id='" + couponReq + "'") == 1980
                    && Scalar(dbPath, "SELECT coupon_item_id FROM gm_gift_orders WHERE request_id='" + couponReq + "'") == 10008774
                    && Scalar(dbPath, "SELECT coupon_discount_percent FROM gm_gift_orders WHERE request_id='" + couponReq + "'") == 10,
                    "coupon gift order stores discounted price, original price, discount and coupon id/percent");
                Check(Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_attachments WHERE item_template_id=10008774") == 0,
                    "coupon used for discount is not mailed as package content");

                // 同请求重放幂等; 改动是否用券参数冲突被拒
                var couponReplay = gm.PurchaseGift(1, "may_elegant", 1, couponReq, true, 10008774);
                Check(Ok(couponReplay)
                    && Json(couponReplay).GetProperty("replayed").GetBoolean()
                    && Json(couponReplay).GetProperty("price").GetInt32() == 17820
                    && Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == ceraUseBefore - 17820
                    && OwnedCoupon(10008774) == 1
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_orders WHERE request_id='" + couponReq + "'") == 1,
                    "coupon purchase replay is idempotent (no double charge/coupon/mail)");
                var couponConflict = gm.PurchaseGift(1, "may_elegant", 1, couponReq, false, null);
                Check(!Ok(couponConflict)
                    && OwnedCoupon(10008774) == 1
                    && Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == ceraUseBefore - 17820,
                    "same requestId changing useCoupon is rejected: " + Err(couponConflict));

                // 参数/未知券/不适用/当前无适用目标校验
                var stateCera = Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1");
                var stateMails = Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages");
                var stateOrders = Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_orders");
                var badParam1 = gm.PurchaseGift(1, "may_elegant", 1, "gift-couponbad-" + Guid.NewGuid().ToString("N"), true, null);
                Check(!Ok(badParam1) && (Err(badParam1) ?? string.Empty).Contains("请选择要使用的优惠券"),
                    "useCoupon without couponItemId rejected: " + Err(badParam1));
                var badParam2 = gm.PurchaseGift(1, "summer_shengqing", 1, "gift-couponbad-" + Guid.NewGuid().ToString("N"), false, 490700082);
                Check(!Ok(badParam2) && (Err(badParam2) ?? string.Empty).Contains("不一致"),
                    "couponItemId without useCoupon rejected: " + Err(badParam2));
                var unknownCoupon = gm.PurchaseGift(1, "may_elegant", 1, "gift-couponbad-" + Guid.NewGuid().ToString("N"), true, 12345678);
                Check(!Ok(unknownCoupon) && (Err(unknownCoupon) ?? string.Empty).Contains("不存在或暂不支持"),
                    "unknown coupon id rejected: " + Err(unknownCoupon));
                var wrongFamilyCoupon = gm.PurchaseGift(1, "national_knight", 1, "gift-couponbad-" + Guid.NewGuid().ToString("N"), true, 490700194);
                Check(!Ok(wrongFamilyCoupon) && (Err(wrongFamilyCoupon) ?? string.Empty).Contains("不能用于"),
                    "490700194 rejected for national_knight: " + Err(wrongFamilyCoupon));
                var noTargetCoupon = gm.PurchaseGift(1, "national_hero", 1, "gift-couponbad-" + Guid.NewGuid().ToString("N"), true, 490700602);
                Check(!Ok(noTargetCoupon) && (Err(noTargetCoupon) ?? string.Empty).Contains("不能用于"),
                    "490700602 has no applicable 2016 gift target and is rejected: " + Err(noTargetCoupon));
                Check(Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == stateCera
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == stateMails
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_orders") == stateOrders
                    && OwnedCoupon(10008774) == 1
                    && OwnedCoupon(490700082) == 1
                    && OwnedCoupon(490700194) == 1
                    && OwnedCoupon(490700602) == 1,
                    "rejected coupon purchases leave cera, mails, orders and coupons untouched");

                // 使用 490700082 购买 summer_shengqing: 28800 -> 25920; 包内赠券 490700194 不直接入包
                var ceraSummerBefore = Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1");
                var summerReq = "gift-couponsummer-" + Guid.NewGuid().ToString("N");
                var summerCouponBuy = gm.PurchaseGift(1, "summer_shengqing", 1, summerReq, true, 490700082);
                Check(Ok(summerCouponBuy), "purchase summer_shengqing with coupon 490700082 ok: " + Err(summerCouponBuy));
                var summerCouponJson = Json(summerCouponBuy);
                Check(summerCouponJson.GetProperty("itemId").GetInt32() == 490700258
                    && summerCouponJson.GetProperty("originalPrice").GetInt32() == 28800
                    && summerCouponJson.GetProperty("discountAmount").GetInt32() == 2880
                    && summerCouponJson.GetProperty("price").GetInt32() == 25920
                    && summerCouponJson.GetProperty("couponItemId").GetInt32() == 490700082
                    && summerCouponJson.GetProperty("couponCountBefore").GetInt32() == 1
                    && summerCouponJson.GetProperty("couponCountAfter").GetInt32() == 0
                    && summerCouponJson.GetProperty("includedCoupons").EnumerateArray()
                        .Any(c => c.GetProperty("itemId").GetInt32() == 490700194),
                    "coupon 490700082 discounts shengqing to 25920 and reports included 490700194");
                Check(Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == ceraSummerBefore - 25920
                    && OwnedCoupon(490700082) == 0
                    && OwnedCoupon(490700194) == 1
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_attachments WHERE item_template_id=490700194") == 0,
                    "summer coupon consumed; included 490700194 not auto-granted into bag or mail");
                Check(Scalar(dbPath, "SELECT price FROM gm_gift_orders WHERE request_id='" + summerReq + "'") == 25920
                    && Scalar(dbPath, "SELECT original_price FROM gm_gift_orders WHERE request_id='" + summerReq + "'") == 28800
                    && Scalar(dbPath, "SELECT discount_amount FROM gm_gift_orders WHERE request_id='" + summerReq + "'") == 2880
                    && Scalar(dbPath, "SELECT coupon_item_id FROM gm_gift_orders WHERE request_id='" + summerReq + "'") == 490700082,
                    "summer coupon order audit fields correct");

                // 已消耗的券再次使用: 缺券拒绝且不扣费/发邮件/建订单
                var ceraMissingBefore = Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1");
                var mailsMissingBefore = Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages");
                var ordersMissingBefore = Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_orders");
                var missingCoupon = gm.PurchaseGift(1, "summer_shengqing", 1, "gift-couponmissing-" + Guid.NewGuid().ToString("N"), true, 490700082);
                Check(!Ok(missingCoupon)
                    && (Err(missingCoupon) ?? string.Empty).Contains("背包中没有")
                    && Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == ceraMissingBefore
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == mailsMissingBefore
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_orders") == ordersMissingBefore,
                    "missing coupon rejected without charge/mail/order: " + Err(missingCoupon));

                // 使用 490700194 购买 national_hero: 33800 -> 30420; 包内赠券 490700602 不直接入包
                var ceraHeroBefore = Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1");
                var heroReq = "gift-couponhero-" + Guid.NewGuid().ToString("N");
                var heroCouponBuy = gm.PurchaseGift(1, "national_hero", 1, heroReq, true, 490700194);
                Check(Ok(heroCouponBuy), "purchase national_hero with coupon 490700194 ok: " + Err(heroCouponBuy));
                var heroCouponJson = Json(heroCouponBuy);
                Check(heroCouponJson.GetProperty("originalPrice").GetInt32() == 33800
                    && heroCouponJson.GetProperty("discountAmount").GetInt32() == 3380
                    && heroCouponJson.GetProperty("price").GetInt32() == 30420
                    && heroCouponJson.GetProperty("couponItemId").GetInt32() == 490700194
                    && heroCouponJson.GetProperty("couponCountBefore").GetInt32() == 1
                    && heroCouponJson.GetProperty("couponCountAfter").GetInt32() == 0
                    && heroCouponJson.GetProperty("includedCoupons").EnumerateArray()
                        .Any(c => c.GetProperty("itemId").GetInt32() == 490700602),
                    "coupon 490700194 discounts hero to 30420 and reports included 490700602");
                Check(Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == ceraHeroBefore - 30420
                    && OwnedCoupon(490700194) == 0
                    && OwnedCoupon(490700602) == 1
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_attachments WHERE item_template_id=490700602") == 0,
                    "hero coupon consumed; included 490700602 not auto-granted into bag or mail");
                Check(Scalar(dbPath, "SELECT price FROM gm_gift_orders WHERE request_id='" + heroReq + "'") == 30420
                    && Scalar(dbPath, "SELECT original_price FROM gm_gift_orders WHERE request_id='" + heroReq + "'") == 33800
                    && Scalar(dbPath, "SELECT discount_amount FROM gm_gift_orders WHERE request_id='" + heroReq + "'") == 3380
                    && Scalar(dbPath, "SELECT coupon_item_id FROM gm_gift_orders WHERE request_id='" + heroReq + "'") == 490700194,
                    "hero coupon order audit fields correct");

                // 事务回滚: 礼包本体邮件 (:pkg) 写入失败时, 点券/背包优惠券/累计次数/邮件/订单全部回滚
                var ceraRollbackBefore = Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1");
                var mailsRollbackBefore = Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages");
                var ordersRollbackBefore = Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_orders");
                var countRollbackBefore = Scalar(dbPath, "SELECT count FROM gm_gift_purchases WHERE account_id=1 AND family_key='may_elegant'");
                Sql(dbPath, @"CREATE TRIGGER reject_gift_coupon_pkg BEFORE INSERT ON mailbox_messages
WHEN NEW.idempotency_key LIKE 'gm:gift-couponrollback%:pkg' BEGIN SELECT RAISE(ABORT,'test coupon package rollback'); END;");
                var couponRollback = gm.PurchaseGift(
                    1, "may_elegant", 2, "gift-couponrollback-" + Guid.NewGuid().ToString("N"), true, 10008774);
                Check(!Ok(couponRollback), "coupon package mail failure returns error: " + Err(couponRollback));
                Check(Scalar(dbPath, "SELECT cera FROM accounts WHERE account_id=1") == ceraRollbackBefore
                    && OwnedCoupon(10008774) == 1
                    && Scalar(dbPath, "SELECT count FROM gm_gift_purchases WHERE account_id=1 AND family_key='may_elegant'") == countRollbackBefore
                    && Scalar(dbPath, "SELECT COUNT(*) FROM mailbox_messages") == mailsRollbackBefore
                    && Scalar(dbPath, "SELECT COUNT(*) FROM gm_gift_orders") == ordersRollbackBefore,
                    "coupon purchase :pkg failure rolls back cera, coupon, count, mail and order");
                Sql(dbPath, "DROP TRIGGER reject_gift_coupon_pkg;");
                Check(OwnedCoupon(10008774) == 1 && OwnedCoupon(490700082) == 0
                    && OwnedCoupon(490700194) == 0 && OwnedCoupon(490700602) == 1,
                    "coupon inventory restored after rollback and audit list consistent");

                Console.WriteLine(_failures == 0
                    ? "GiftSelfTest OK"
                    : "GiftSelfTest FAIL: " + _failures);
                return _failures == 0 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("GiftSelfTest EXCEPTION: " + ex);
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

        private static void Seed(string dbPath)
        {
            Sql(dbPath, @"
INSERT INTO accounts(account_id,m_id,password_hash,cera) VALUES
(1,'gift-account-1','',200000),
(2,'gift-account-2','',0);
INSERT INTO characters(character_id,account_id,name,job,grow_type,level,exp,slot_index) VALUES
(1,1,'GiftSword',0,0,1,0,0),
(2,1,'GiftLancer',13,0,1,0,1),
(3,1,'GiftMage',8,0,1,0,2),
(4,2,'GiftLancer2',13,0,1,0,3);");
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
