using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using DfoGmTool.ServerCore.Game.Inventory;
using Microsoft.Data.Sqlite;

namespace DfoGmTool.Services
{
    // 2016 国庆花篮商店: 读取角色背包内的国庆节庆典邀请函, 按官方兑换价扣减后邮件发放商品。
    // 官方花篮每日轮换, 这里不做轮换, 直接列出 oneadayitemshop.shp 的并集。
    public sealed partial class GmService
    {
        private const int FlowerShopInvitationItemId = 490700573;
        private const string FlowerShopInvitationFallbackName = "国庆节庆典邀请函";
        private const int FlowerShopMaxPurchaseCount = 99;

        private sealed class FlowerShopItemDefinition
        {
            public int ItemId;
            public int Price;
            public string FallbackName;
            public string Group;
            public string Note;
        }

        // 价格取自 Script.pvf 各物品的 [need material] 490700573 N, 与官方花篮一致。
        private static readonly FlowerShopItemDefinition[] FlowerShopDefinitions = new[]
        {
            new FlowerShopItemDefinition { ItemId = 490700574, Price = 5, FallbackName = "2016国庆史诗武器袖珍罐 (鬼剑士/黑暗武士/守护者)", Group = "史诗武器袖珍罐", Note = "随机抽取 Lv60~Lv85 史诗武器" },
            new FlowerShopItemDefinition { ItemId = 490700575, Price = 5, FallbackName = "2016国庆史诗武器袖珍罐 (格斗家)", Group = "史诗武器袖珍罐", Note = "随机抽取 Lv60~Lv85 史诗武器" },
            new FlowerShopItemDefinition { ItemId = 490700576, Price = 5, FallbackName = "2016国庆史诗武器袖珍罐 (神枪手)", Group = "史诗武器袖珍罐", Note = "随机抽取 Lv60~Lv85 史诗武器" },
            new FlowerShopItemDefinition { ItemId = 490700577, Price = 5, FallbackName = "2016国庆史诗武器袖珍罐 (魔法师/缔造者)", Group = "史诗武器袖珍罐", Note = "随机抽取 Lv60~Lv85 史诗武器" },
            new FlowerShopItemDefinition { ItemId = 490700578, Price = 5, FallbackName = "2016国庆史诗武器袖珍罐 (圣职者)", Group = "史诗武器袖珍罐", Note = "随机抽取 Lv60~Lv85 史诗武器" },
            new FlowerShopItemDefinition { ItemId = 490700579, Price = 5, FallbackName = "2016国庆史诗武器袖珍罐 (暗夜使者)", Group = "史诗武器袖珍罐", Note = "随机抽取 Lv60~Lv85 史诗武器" },
            new FlowerShopItemDefinition { ItemId = 490700580, Price = 5, FallbackName = "2016国庆史诗武器袖珍罐 (魔枪士)", Group = "史诗武器袖珍罐", Note = "随机抽取 Lv60~Lv85 史诗武器" },
            new FlowerShopItemDefinition { ItemId = 2681594, Price = 6, FallbackName = "稀有装扮兑换券", Group = "装扮", Note = "兑换稀有装扮 1 个部位，无期限" },
            new FlowerShopItemDefinition { ItemId = 490700583, Price = 10, FallbackName = "稀有克隆装扮礼盒 (1部位)", Group = "装扮", Note = "选择获得符合自身职业的稀有克隆装扮 1 个部位" },
            new FlowerShopItemDefinition { ItemId = 490700584, Price = 35, FallbackName = "追忆之稀有装扮套装礼盒", Group = "装扮", Note = "从国服第 2~5 期稀有装扮中选择 1 套" },
            new FlowerShopItemDefinition { ItemId = 490700585, Price = 3, FallbackName = "+10 装备强化券", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700586, Price = 6, FallbackName = "+11 装备强化券", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700587, Price = 14, FallbackName = "+12 装备强化券", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700588, Price = 4, FallbackName = "+5 装备锻造券", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700589, Price = 8, FallbackName = "+6 装备锻造券", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700590, Price = 12, FallbackName = "+7 装备锻造券", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700591, Price = 5, FallbackName = "+10 装备增幅券", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700592, Price = 12, FallbackName = "+11 装备增幅券", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700593, Price = 6, FallbackName = "2016国庆黄金增幅书", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700594, Price = 2, FallbackName = "2016国庆祝福强化券", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700595, Price = 2, FallbackName = "+9 装备强化券", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700596, Price = 2, FallbackName = "+3 装备锻造券", Group = "强化 / 锻造 / 增幅" },
            new FlowerShopItemDefinition { ItemId = 490700581, Price = 2, FallbackName = "异次元碎片礼盒", Group = "材料 / 其他", Note = "随机获得 1~50 个异次元碎片" },
            new FlowerShopItemDefinition { ItemId = 490700582, Price = 2, FallbackName = "宇宙灵魂礼盒", Group = "材料 / 其他", Note = "随机获得 1~50 个宇宙灵魂" },
            new FlowerShopItemDefinition { ItemId = 490700597, Price = 2, FallbackName = "2016国庆装备强化保护券", Group = "材料 / 其他" },
            new FlowerShopItemDefinition { ItemId = 490700598, Price = 3, FallbackName = "2016国庆装备增幅保护券", Group = "材料 / 其他" },
            new FlowerShopItemDefinition { ItemId = 490700599, Price = 3, FallbackName = "勇者跨界石", Group = "材料 / 其他", Note = "将无法交易的勇者装备转移到账号金库" },
            new FlowerShopItemDefinition { ItemId = 490700600, Price = 2, FallbackName = "卡美洛骑士印章礼袋 (100个)", Group = "材料 / 其他", Note = "获得 100 个卡美洛骑士印章" },
            new FlowerShopItemDefinition { ItemId = 490700601, Price = 1, FallbackName = "遗忘之契约礼盒", Group = "材料 / 其他", Note = "获得遗忘之契约 (1天)" },
        };

        private static FlowerShopItemDefinition FindFlowerShopItem(int itemId)
        {
            foreach (var definition in FlowerShopDefinitions)
                if (definition.ItemId == itemId)
                    return definition;
            return null;
        }

        private string ResolveFlowerShopItemName(int itemId, string fallbackName)
            => ResolveGiftItemName(itemId, fallbackName);

        public object GetFlowerShop(int characterId)
        {
            if (!_pvfIndex.IsReady)
                return Error("PVF 物品索引还在构建中，请稍后重试");

            int accountId;
            if (!TryGetAccountId(characterId, out accountId))
                return Error("角色不存在: " + characterId);

            try
            {
                var flowerCount = _inventory.CountByTemplateId(
                    characterId, accountId, FlowerShopInvitationItemId, InventoryListType.Main);
                var invitationName = ResolveFlowerShopItemName(
                    FlowerShopInvitationItemId, FlowerShopInvitationFallbackName);
                var items = new List<object>(FlowerShopDefinitions.Length);
                foreach (var definition in FlowerShopDefinitions)
                {
                    items.Add(new
                    {
                        itemId = definition.ItemId,
                        name = ResolveFlowerShopItemName(definition.ItemId, definition.FallbackName),
                        group = definition.Group,
                        price = definition.Price,
                        note = definition.Note,
                        affordable = flowerCount >= definition.Price,
                    });
                }

                var onlineStatus = _onlineStatus.GetStatus(characterId);
                var purchaseAllowed = onlineStatus.Known && !onlineStatus.Online;
                var note = purchaseAllowed
                    ? "已检测到角色当前离线，可直接兑换；商品通过系统邮件发放到当前角色邮箱。"
                    : onlineStatus.Known
                        ? "检测到角色当前在线，不能兑换：请先让角色返回选角界面（角色离线），页面会自动刷新为可兑换。"
                        : "无法检测角色在线状态（" + (onlineStatus.Error ?? "未找到服务端日志 server.log")
                          + "），暂不能兑换，请确认服务端日志正常后重试。";
                return new
                {
                    success = true,
                    characterId,
                    accountId,
                    invitationItemId = FlowerShopInvitationItemId,
                    invitationName,
                    flowerCount,
                    onlineStatusKnown = onlineStatus.Known,
                    characterOnline = onlineStatus.Online,
                    onlineStatusError = onlineStatus.Error,
                    purchaseAllowed,
                    offlineRequired = true,
                    items = items.ToArray(),
                    note,
                };
            }
            catch (SqliteException ex)
            {
                return Error("读取花篮商店数据失败: " + ex.Message);
            }
        }

        private string ValidateFlowerShopCharacterOffline(int characterId)
        {
            var status = _onlineStatus.GetStatus(characterId);
            if (!status.Known)
            {
                return "无法检测角色在线状态：" + (status.Error ?? "未找到服务端日志 server.log")
                    + "。为避免在线角色旧背包覆盖扣除结果，暂时不能兑换，请确认服务端日志正常后重试。";
            }
            if (status.Online)
            {
                return "检测到角色当前在线，不能兑换：请先让角色返回选角界面（角色离线）后再兑换，否则服务端会用内存中的旧背包覆盖数据库，导致花篮不扣除。";
            }
            return null;
        }

        public object PurchaseFlowerShopItem(
            int characterId, int itemId, int count, string requestId)
        {
            requestId = (requestId ?? string.Empty).Trim();
            if (!GiftRequestIdPattern.IsMatch(requestId))
                return Error("兑换请求编号无效，请刷新页面后重试");
            if (count <= 0)
                return Error("兑换数量必须大于 0");
            if (count > FlowerShopMaxPurchaseCount)
                return Error("单次兑换数量不能超过 " + FlowerShopMaxPurchaseCount.ToString(CultureInfo.InvariantCulture));
            // 花篮是角色背包物品，GM 只能直写数据库；在线角色仍持有旧背包快照，
            // 服务端下次保存会把已扣除的花篮原样写回（商品却已通过邮件被领取）。
            // 由工具直接读取服务端 server.log 的会话登记自动检测，不依赖页面手动确认。
            var offlineError = ValidateFlowerShopCharacterOffline(characterId);
            if (offlineError != null)
                return Error(offlineError);
            var definition = FindFlowerShopItem(itemId);
            if (definition == null)
                return Error("该商品不在 2016 国庆花篮商店兑换列表中: " + itemId.ToString(CultureInfo.InvariantCulture));
            if (!_pvfIndex.IsReady)
                return Error("PVF 物品索引还在构建中，请稍后重试");

            var totalPrice = checked(definition.Price * count);
            var itemName = ResolveFlowerShopItemName(definition.ItemId, definition.FallbackName);
            var invitationName = ResolveFlowerShopItemName(
                FlowerShopInvitationItemId, FlowerShopInvitationFallbackName);

            try
            {
                using var connection = new SqliteConnection(_config.ConnectionString);
                connection.Open();
                EnsureFlowerShopTables(connection);
                using var transaction = connection.BeginTransaction();

                // 同一请求编号重放: 直接返回已成功的原结果, 不重复扣花篮/发商品
                using (var replayCommand = connection.CreateCommand())
                {
                    replayCommand.Transaction = transaction;
                    replayCommand.CommandText = @"
SELECT character_id, item_template_id, count, result_json
FROM gm_flower_orders
WHERE request_id=@rid
LIMIT 1;";
                    replayCommand.Parameters.AddWithValue("@rid", requestId);
                    using var reader = replayCommand.ExecuteReader();
                    if (reader.Read())
                    {
                        var storedCharacterId = reader.GetInt32(0);
                        var storedItemId = reader.GetInt32(1);
                        var storedCount = reader.GetInt32(2);
                        var storedJson = reader.GetString(3);
                        reader.Close();
                        if (storedCharacterId != characterId
                            || storedItemId != definition.ItemId
                            || storedCount != count)
                            return Error("同一请求编号已用于其他花篮兑换，请刷新页面后重试");
                        if (JsonNode.Parse(storedJson) is JsonObject replayResult)
                        {
                            replayResult["replayed"] = true;
                            return replayResult;
                        }
                        return Error("花篮兑换订单记录损坏，请刷新页面后重试");
                    }
                }

                if (!TryLoadGiftCharacter(connection, transaction, characterId, out var accountId, out _))
                    return Error("角色不存在: " + characterId);

                var flowerBefore = _inventory.CountByTemplateId(
                    connection, transaction, characterId, FlowerShopInvitationItemId, InventoryListType.Main);
                if (flowerBefore < totalPrice)
                    return Error("「" + invitationName + "」不足：兑换「" + itemName + "」×"
                        + count.ToString(CultureInfo.InvariantCulture) + " 需要 "
                        + totalPrice.ToString(CultureInfo.InvariantCulture) + " 张，当前角色背包中有 "
                        + flowerBefore.ToString(CultureInfo.InvariantCulture) + " 张");

                var offlineErrorAtWrite = ValidateFlowerShopCharacterOffline(characterId);
                if (offlineErrorAtWrite != null)
                    return Error(offlineErrorAtWrite);

                if (!_inventory.TryRemoveByTemplateId(
                        connection,
                        transaction,
                        characterId,
                        accountId,
                        FlowerShopInvitationItemId,
                        totalPrice,
                        out _,
                        out _,
                        InventoryListType.Main))
                {
                    return Error("扣除「" + invitationName + "」失败：当前角色背包数量不足，请刷新页面后重试");
                }

                var mail = _systemMail.SendItemGrant(
                    characterId,
                    accountId,
                    definition.ItemId,
                    count,
                    new ItemGrantOptions(),
                    requestId + ":item",
                    itemName,
                    connection,
                    transaction);
                if (!mail.Success)
                    return Error(mail.Error ?? "商品邮件发放失败");

                var flowerAfter = flowerBefore - totalPrice;
                var result = new
                {
                    success = true,
                    replayed = false,
                    characterId,
                    accountId,
                    itemId = definition.ItemId,
                    itemName,
                    unitPrice = definition.Price,
                    count,
                    totalPrice,
                    flowerItemId = FlowerShopInvitationItemId,
                    flowerName = invitationName,
                    flowerBefore,
                    flowerAfter,
                    messageId = mail.MessageId,
                    messageIds = mail.MessageIds,
                };

                using (var insert = connection.CreateCommand())
                {
                    insert.Transaction = transaction;
                    insert.CommandText = @"
INSERT INTO gm_flower_orders
(request_id, account_id, character_id, item_template_id, unit_price, count,
 flower_before, flower_after, result_json, created_at)
VALUES (@rid, @aid, @cid, @item, @price, @count, @before, @after, @json, @ts);";
                    insert.Parameters.AddWithValue("@rid", requestId);
                    insert.Parameters.AddWithValue("@aid", accountId);
                    insert.Parameters.AddWithValue("@cid", characterId);
                    insert.Parameters.AddWithValue("@item", definition.ItemId);
                    insert.Parameters.AddWithValue("@price", definition.Price);
                    insert.Parameters.AddWithValue("@count", count);
                    insert.Parameters.AddWithValue("@before", flowerBefore);
                    insert.Parameters.AddWithValue("@after", flowerAfter);
                    insert.Parameters.AddWithValue("@json", JsonSerializer.Serialize(result));
                    insert.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    insert.ExecuteNonQuery();
                }

                transaction.Commit();
                return result;
            }
            catch (SqliteException ex)
            {
                return Error("花篮兑换写入数据库失败: " + ex.Message);
            }
            catch (OverflowException)
            {
                return Error("兑换数量超出范围");
            }
        }

        private static void EnsureFlowerShopTables(SqliteConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE IF NOT EXISTS gm_flower_orders (
    request_id TEXT PRIMARY KEY,
    account_id INTEGER NOT NULL,
    character_id INTEGER NOT NULL,
    item_template_id INTEGER NOT NULL,
    unit_price INTEGER NOT NULL,
    count INTEGER NOT NULL,
    flower_before INTEGER NOT NULL,
    flower_after INTEGER NOT NULL,
    result_json TEXT NOT NULL,
    created_at INTEGER NOT NULL
);";
            command.ExecuteNonQuery();
        }
    }
}
