using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DfoGmTool.ServerCore.Game.Currency;
using DfoGmTool.ServerCore.Game.Inventory;
using Microsoft.Data.Sqlite;

namespace DfoGmTool.Services
{
    // 2016 礼包购买: 账号点券扣费 + 礼包本体整包邮件 + 账号累计多买多送独立邮件。
    // 订单/累计表由工具自建(gm_gift_*), 不修改服务端原有表结构。
    public sealed partial class GmService
    {
        private static readonly Regex GiftPackageNamePattern = new Regex(
            @"^2016(?<kw>.+?)礼包(?:\s*(?<tier>[1-9]))?\s*\((?<job>[^)]+)\)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GiftRequestIdPattern = new Regex(
            "^[A-Za-z0-9:_-]{8,110}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private sealed class GiftBonusRule
        {
            public int Threshold;
            public int ItemId;
            public string FallbackName;
            public string ThresholdLabel;
            public string ShortLabel;
            public bool Repeating;
        }

        private sealed class GiftFamilyDefinition
        {
            public string Key;
            public string Name;
            public string Keyword;
            public string Category;
            public int Price;
            public string Note;
            public string NoBonusNote;
            public int InvitationsPerPackage;
            public GiftBonusRule[] BonusRules;
        }

        private sealed class GiftVariantInfo
        {
            public int Tier;
            public int ItemId;
            public string Name;
            public string JobLabel;
            public int Price;
        }

        private sealed class GiftCouponDefinition
        {
            public int ItemId;
            public string FallbackName;
            public int DiscountPercent;
            public string[] FamilyKeys;
            public string ApplicableLabel;
            public string SourceLabel;
            public string Note;
        }

        // 礼包优惠券规则取自 Script.pvf:
        // 10008774 由 2016 春节礼包内容物赠出, 可用于 2016 五一礼包 (减免 10%);
        // 490700082 由 2016 五一礼包内容物赠出, 可用于 2016 夏日礼包 (减免 10%);
        // 490700194 由 2016 夏日礼包内容物赠出, 仅可用于 2016 国庆高级礼包 (9 折);
        // 490700602 由 2016 国庆礼包内容物赠出, 面向 2017 春节礼包, 当前 2016 列表暂无适用目标。
        private static readonly GiftCouponDefinition[] GiftCouponDefinitions = new[]
        {
            new GiftCouponDefinition
            {
                ItemId = 10008774,
                FallbackName = "2016年劳动节礼包优惠券",
                DiscountPercent = 10,
                FamilyKeys = new[] { "may_dream", "may_elegant" },
                ApplicableLabel = "2016 五一礼包（梦幻贵族 / 优雅贵族）",
                SourceLabel = "2016 春节礼包",
                Note = "由 2016 春节礼包内容物赠出，购买 2016 五一礼包时可选使用，减免 10%（9 折）。",
            },
            new GiftCouponDefinition
            {
                ItemId = 490700082,
                FallbackName = "2016年夏季礼包优惠券",
                DiscountPercent = 10,
                FamilyKeys = new[] { "summer_shengqing", "summer_sunny" },
                ApplicableLabel = "2016 夏日礼包（盛晴狂欢 / 阳光假期）",
                SourceLabel = "2016 五一礼包",
                Note = "由 2016 五一礼包内容物赠出，购买 2016 夏日礼包时可选使用，减免 10%（9 折）。",
            },
            new GiftCouponDefinition
            {
                ItemId = 490700194,
                FallbackName = "2016国庆节礼包9折优惠券",
                DiscountPercent = 10,
                FamilyKeys = new[] { "national_hero" },
                ApplicableLabel = "2016 国庆高级礼包（英雄诗篇）",
                SourceLabel = "2016 夏日礼包",
                Note = "由 2016 夏日礼包内容物赠出，仅可用于购买 2016 国庆高级礼包「英雄诗篇」，9 折优惠。",
            },
            new GiftCouponDefinition
            {
                ItemId = 490700602,
                FallbackName = "2017年春节礼包优惠券",
                DiscountPercent = 10,
                FamilyKeys = Array.Empty<string>(),
                ApplicableLabel = "2017 春节特别礼包（当前 2016 礼包列表暂不适用）",
                SourceLabel = "2016 国庆礼包",
                Note = "由 2016 国庆礼包内容物赠出，适用于 2017 春节特别礼包；当前 2016 系列礼包暂无可使用目标。",
            },
        };

        private static GiftCouponDefinition FindGiftCouponDefinition(int itemId)
        {
            foreach (var coupon in GiftCouponDefinitions)
            {
                if (coupon.ItemId == itemId)
                    return coupon;
            }
            return null;
        }

        private static bool GiftCouponAppliesToFamily(GiftCouponDefinition coupon, string familyKey)
        {
            if (coupon == null || coupon.FamilyKeys == null || string.IsNullOrEmpty(familyKey))
                return false;
            foreach (var key in coupon.FamilyKeys)
            {
                if (string.Equals(key, familyKey, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static string GiftCouponDiscountLabel(int discountPercent)
        {
            if (discountPercent <= 0 || discountPercent >= 100)
                return "";
            if (discountPercent % 10 == 0)
                return ((100 - discountPercent) / 10).ToString(CultureInfo.InvariantCulture) + "折";
            return "减" + discountPercent.ToString(CultureInfo.InvariantCulture) + "%";
        }

        private static readonly GiftFamilyDefinition[] GiftFamilyDefinitions = new[]
        {
            new GiftFamilyDefinition
            {
                Key = "spring_wending",
                Name = "2016春节礼包·问鼎天下",
                Keyword = "问鼎天下",
                Category = "春节",
                Price = 39900,
                Note = "2016 春节高级礼包，官方售价 39900 点券（魔枪士专属版 34900 点券）；颜色 1-4 同价，按角色职业自动匹配。",
                BonusRules = new[]
                {
                    new GiftBonusRule { Threshold = 2, ItemId = 10008753, FallbackName = "2016年春节礼包二重礼盒", ThresholdLabel = "第 2 套", ShortLabel = "2套" },
                    new GiftBonusRule { Threshold = 3, ItemId = 10008754, FallbackName = "2016年春节礼包三重礼盒", ThresholdLabel = "第 3 套", ShortLabel = "3套" },
                    new GiftBonusRule { Threshold = 4, ItemId = 10008755, FallbackName = "2016年春节礼包四重礼盒", ThresholdLabel = "第 4 套", ShortLabel = "4套" },
                    new GiftBonusRule { Threshold = 5, ItemId = 10008756, FallbackName = "2016年春节礼包五重礼盒", ThresholdLabel = "第 5 套", ShortLabel = "5套" },
                    new GiftBonusRule { Threshold = 6, ItemId = 10008757, FallbackName = "2016年春节礼包六重礼盒", ThresholdLabel = "第 6 套", ShortLabel = "6套" },
                    new GiftBonusRule { Threshold = 7, ItemId = 10008758, FallbackName = "2016年春节礼包七重礼盒", ThresholdLabel = "第 7 套", ShortLabel = "7套" },
                    new GiftBonusRule { Threshold = 8, ItemId = 10008759, FallbackName = "2016年春节礼包八重礼盒", ThresholdLabel = "第 8 套", ShortLabel = "8套" },
                    new GiftBonusRule { Threshold = 9, ItemId = 10008760, FallbackName = "2016年春节礼包九重礼盒", ThresholdLabel = "第 9 套", ShortLabel = "9套" },
                    new GiftBonusRule { Threshold = 10, ItemId = 10008761, FallbackName = "2016年春节礼包十重礼盒", ThresholdLabel = "第 10 套", ShortLabel = "10套" },
                    new GiftBonusRule { Threshold = 11, ItemId = 10008773, FallbackName = "后汉皇室宝物礼盒", ThresholdLabel = "第 11 套起每套", ShortLabel = "11套起每套", Repeating = true },
                },
            },
            new GiftFamilyDefinition
            {
                Key = "spring_qunxiong",
                Name = "2016春节礼包·群雄逐鹿",
                Keyword = "群雄逐鹿",
                Category = "春节",
                Price = 19900,
                Note = "2016 春节普通礼包，官方售价 19900 点券；颜色 1-4 同价，按角色职业自动匹配。",
                NoBonusNote = "该礼包官方无多买多送奖励。",
            },
            new GiftFamilyDefinition
            {
                Key = "may_dream",
                Name = "2016五一礼包·梦幻贵族",
                Keyword = "梦幻贵族",
                Category = "五一",
                Price = 26800,
                Note = "2016 五一高级礼包，官方售价 26800 点券；颜色 1-2 同价，按角色职业自动匹配。",
                BonusRules = new[]
                {
                    new GiftBonusRule { Threshold = 2, ItemId = 490700087, FallbackName = "欢乐贵族礼盒", ThresholdLabel = "第 2 套", ShortLabel = "2套" },
                    new GiftBonusRule { Threshold = 3, ItemId = 490700088, FallbackName = "幸福贵族礼盒", ThresholdLabel = "第 3 套", ShortLabel = "3套" },
                    new GiftBonusRule { Threshold = 4, ItemId = 490700089, FallbackName = "贵族尊享礼盒", ThresholdLabel = "第 4 套", ShortLabel = "4套" },
                    new GiftBonusRule { Threshold = 5, ItemId = 490700090, FallbackName = "劳动节纪念礼盒", ThresholdLabel = "第 5 套起每套", ShortLabel = "5套起每套", Repeating = true },
                },
            },
            new GiftFamilyDefinition
            {
                Key = "may_elegant",
                Name = "2016五一礼包·优雅贵族",
                Keyword = "优雅贵族",
                Category = "五一",
                Price = 19800,
                Note = "2016 五一普通礼包，官方售价 19800 点券；颜色 1-2 同价，按角色职业自动匹配。",
                NoBonusNote = "该礼包官方无多买多送奖励。",
            },
            new GiftFamilyDefinition
            {
                Key = "summer_shengqing",
                Name = "2016夏日礼包·盛晴狂欢",
                Keyword = "夏日盛晴狂欢",
                Category = "夏日",
                Price = 28800,
                Note = "2016 夏日高级礼包，官方售价 28800 点券；颜色 1-4 同价，按角色职业自动匹配。",
                BonusRules = new[]
                {
                    new GiftBonusRule { Threshold = 2, ItemId = 490700203, FallbackName = "2016夏日礼包礼盒 1", ThresholdLabel = "第 2 套", ShortLabel = "2套" },
                    new GiftBonusRule { Threshold = 3, ItemId = 490700204, FallbackName = "2016夏日礼包礼盒 2", ThresholdLabel = "第 3 套", ShortLabel = "3套" },
                    new GiftBonusRule { Threshold = 4, ItemId = 490700205, FallbackName = "2016夏日礼包礼盒 3", ThresholdLabel = "第 4 套", ShortLabel = "4套" },
                    new GiftBonusRule { Threshold = 5, ItemId = 490700186, FallbackName = "夏日盛晴狂欢神秘礼盒", ThresholdLabel = "第 5 套起每套", ShortLabel = "5套起每套", Repeating = true },
                },
            },
            new GiftFamilyDefinition
            {
                Key = "summer_sunny",
                Name = "2016夏日礼包·阳光假期",
                Keyword = "夏日阳光假期",
                Category = "夏日",
                Price = 19800,
                Note = "2016 夏日普通礼包，官方售价 19800 点券；颜色 1-4 同价，按角色职业自动匹配。",
                NoBonusNote = "该礼包官方无多买多送奖励。",
            },
            new GiftFamilyDefinition
            {
                Key = "samba",
                Name = "2016热辣桑巴礼包",
                Keyword = "热辣桑巴",
                Category = "特殊",
                Price = 18800,
                Note = "2016 特殊礼包，官方售价 18800 点券；颜色 1-3 同价，按角色职业自动匹配。",
                NoBonusNote = "该礼包官方无多买多送奖励。",
            },
            new GiftFamilyDefinition
            {
                Key = "national_hero",
                Name = "2016国庆礼包·英雄诗篇",
                Keyword = "国庆英雄诗篇",
                Category = "国庆",
                Price = 33800,
                Note = "2016 国庆高级礼包，官方售价 33800 点券；颜色 1-4 同价，按角色职业自动匹配。",
                InvitationsPerPackage = 5,
            },
            new GiftFamilyDefinition
            {
                Key = "national_knight",
                Name = "2016国庆礼包·骑士之歌",
                Keyword = "国庆骑士之歌",
                Category = "国庆",
                Price = 19900,
                Note = "2016 国庆普通礼包，官方售价 19900 点券；颜色 1-4 同价，按角色职业自动匹配。",
                NoBonusNote = "该礼包官方无多买多送奖励。",
            },
        };

        private static GiftFamilyDefinition FindGiftFamily(string key)
        {
            if (string.IsNullOrEmpty(key))
                return null;
            foreach (var family in GiftFamilyDefinitions)
            {
                if (string.Equals(family.Key, key, StringComparison.Ordinal))
                    return family;
            }
            return null;
        }

        private static string[] GiftJobLabels(int job)
        {
            switch (job)
            {
                case 0:
                case 9:
                    return new[] { "鬼剑士/黑暗武士", "鬼剑士", "黑暗武士" };
                case 1:
                    return new[] { "格斗家" };
                case 2:
                    return new[] { "神枪手" };
                case 3:
                    return new[] { "魔法师/缔造者", "魔法师", "缔造者" };
                case 4:
                    return new[] { "圣职者" };
                case 5:
                    return new[] { "女枪手" };
                case 6:
                    return new[] { "暗夜使者" };
                case 7:
                    return new[] { "男格斗家" };
                case 8:
                    return new[] { "男法师", "男魔法师" };
                case 10:
                    return new[] { "魔法师/缔造者", "缔造者", "魔法师" };
                case 11:
                    return new[] { "女鬼剑士" };
                case 12:
                    return new[] { "守护者" };
                case 13:
                    return new[] { "魔枪士" };
                default:
                    return Array.Empty<string>();
            }
        }

        private static string GiftTierLabel(int tier)
        {
            return tier > 0
                ? "颜色" + tier.ToString(CultureInfo.InvariantCulture)
                : "默认";
        }

        private static int ResolveGiftVariantPrice(GiftFamilyDefinition family, string jobLabel, int tier)
        {
            // 2016 春节问鼎天下后期补充的魔枪士专属包, 官方售价 34900 点券
            if (string.Equals(family.Key, "spring_wending", StringComparison.Ordinal)
                && string.Equals(jobLabel, "魔枪士", StringComparison.Ordinal))
                return 34900;
            return family.Price;
        }

        private string ResolveGiftItemName(int itemId, string fallbackName)
        {
            var resolved = _pvfIndex.ResolveItemName(itemId);
            if (!string.IsNullOrWhiteSpace(resolved))
                return resolved;
            return !string.IsNullOrWhiteSpace(fallbackName)
                ? fallbackName
                : "物品 " + itemId.ToString(CultureInfo.InvariantCulture);
        }

        private object[] DescribeGiftContents(int itemId)
        {
            var contents = _pvfIndex.ResolvePackageContents(itemId);
            if (contents == null || contents.Count == 0)
                return Array.Empty<object>();
            var list = new List<object>(contents.Count);
            foreach (var content in contents)
            {
                list.Add(new
                {
                    itemId = content.ItemId,
                    name = string.IsNullOrEmpty(content.Name)
                        ? "#" + content.ItemId.ToString(CultureInfo.InvariantCulture)
                        : content.Name,
                    count = content.Count,
                });
            }
            return list.ToArray();
        }

        private object[] DescribeGiftIncludedCoupons(int packageItemId)
        {
            var contents = _pvfIndex.ResolvePackageContents(packageItemId);
            if (contents == null || contents.Count == 0)
                return Array.Empty<object>();
            var counts = new Dictionary<int, int>();
            var order = new List<int>();
            foreach (var content in contents)
            {
                if (FindGiftCouponDefinition(content.ItemId) == null || content.Count <= 0)
                    continue;
                if (!counts.ContainsKey(content.ItemId))
                {
                    counts[content.ItemId] = 0;
                    order.Add(content.ItemId);
                }
                counts[content.ItemId] += content.Count;
            }
            var list = new List<object>(order.Count);
            foreach (var itemId in order)
            {
                var coupon = FindGiftCouponDefinition(itemId);
                list.Add(new
                {
                    itemId = coupon.ItemId,
                    name = ResolveGiftItemName(coupon.ItemId, coupon.FallbackName),
                    count = counts[itemId],
                    discountPercent = coupon.DiscountPercent,
                    discountLabel = GiftCouponDiscountLabel(coupon.DiscountPercent),
                    applicableFamilyKeys = coupon.FamilyKeys,
                    applicableLabel = coupon.ApplicableLabel,
                    note = coupon.Note,
                });
            }
            return list.ToArray();
        }

        private object[] BuildGiftCouponList(SqliteConnection connection, int characterId)
        {
            var list = new List<object>(GiftCouponDefinitions.Length);
            foreach (var coupon in GiftCouponDefinitions)
            {
                var ownedCount = _inventory.CountByTemplateId(
                    connection,
                    null,
                    characterId,
                    coupon.ItemId,
                    InventoryListType.Main);
                list.Add(new
                {
                    itemId = coupon.ItemId,
                    name = ResolveGiftItemName(coupon.ItemId, coupon.FallbackName),
                    discountPercent = coupon.DiscountPercent,
                    discountLabel = GiftCouponDiscountLabel(coupon.DiscountPercent),
                    applicableFamilyKeys = coupon.FamilyKeys,
                    applicableLabel = coupon.ApplicableLabel,
                    sourceLabel = coupon.SourceLabel,
                    note = coupon.Note,
                    hasApplicableTarget = coupon.FamilyKeys.Length > 0,
                    ownedCount,
                });
            }
            return list.ToArray();
        }

        private string ValidateGiftCharacterOffline(int characterId)
        {
            var status = _onlineStatus.GetStatus(characterId);
            if (!status.Known)
            {
                return "无法检测角色在线状态：" + (status.Error ?? "未找到服务端日志 server.log")
                    + "。为避免角色在线时旧背包覆盖优惠券扣除结果，暂时不能购买礼包，请确认服务端日志正常后重试。";
            }
            if (status.Online)
            {
                return "检测到角色当前在线，不能购买礼包：请先让角色返回选角界面（角色离线）后再购买，否则服务端会用内存中的旧背包覆盖数据库，导致优惠券无法扣除。";
            }
            return null;
        }

        private Dictionary<string, Dictionary<string, Dictionary<int, GiftVariantInfo>>> BuildGiftVariantIndex()
        {
            var keywordToFamily = new Dictionary<string, GiftFamilyDefinition>(StringComparer.Ordinal);
            foreach (var family in GiftFamilyDefinitions)
                keywordToFamily[family.Keyword] = family;

            var result = new Dictionary<string, Dictionary<string, Dictionary<int, GiftVariantInfo>>>(StringComparer.Ordinal);
            var items = _pvfIndex.AllItems;
            if (items == null)
                return result;

            foreach (var entry in items)
            {
                if (!string.Equals(entry.Kind, "stackable", StringComparison.Ordinal))
                    continue;
                var name = entry.Name;
                if (string.IsNullOrEmpty(name) || !name.StartsWith("2016", StringComparison.Ordinal) || name.IndexOf("礼包", StringComparison.Ordinal) < 0)
                    continue;
                var match = GiftPackageNamePattern.Match(name.Trim());
                if (!match.Success)
                    continue;
                var keyword = match.Groups["kw"].Value;
                if (!keywordToFamily.TryGetValue(keyword, out var family))
                    continue;
                var tierText = match.Groups["tier"].Value;
                var tier = 0;
                if (!string.IsNullOrEmpty(tierText)
                    && !int.TryParse(tierText, NumberStyles.None, CultureInfo.InvariantCulture, out tier))
                    continue;
                var jobLabel = match.Groups["job"].Value.Trim();
                if (jobLabel.Length == 0)
                    continue;

                if (!result.TryGetValue(family.Key, out var byJob))
                {
                    byJob = new Dictionary<string, Dictionary<int, GiftVariantInfo>>(StringComparer.Ordinal);
                    result[family.Key] = byJob;
                }
                if (!byJob.TryGetValue(jobLabel, out var byTier))
                {
                    byTier = new Dictionary<int, GiftVariantInfo>();
                    byJob[jobLabel] = byTier;
                }
                if (byTier.ContainsKey(tier))
                    continue;
                byTier[tier] = new GiftVariantInfo
                {
                    Tier = tier,
                    ItemId = entry.Id,
                    Name = name.Trim(),
                    JobLabel = jobLabel,
                    Price = ResolveGiftVariantPrice(family, jobLabel, tier),
                };
            }
            return result;
        }

        private static Dictionary<int, GiftVariantInfo> FindGiftVariantsForJob(
            Dictionary<string, Dictionary<string, Dictionary<int, GiftVariantInfo>>> allVariants,
            string familyKey,
            int job)
        {
            if (allVariants == null || !allVariants.TryGetValue(familyKey, out var byJob) || byJob == null)
                return null;
            foreach (var label in GiftJobLabels(job))
            {
                if (byJob.TryGetValue(label, out var byTier) && byTier != null && byTier.Count > 0)
                    return byTier;
            }
            return null;
        }

        private object BuildGiftMultiBuyInfo(GiftFamilyDefinition family, int count)
        {
            if (family.BonusRules != null && family.BonusRules.Length > 0)
            {
                var rules = new List<object>(family.BonusRules.Length);
                GiftBonusRule next = null;
                foreach (var rule in family.BonusRules)
                {
                    var name = ResolveGiftItemName(rule.ItemId, rule.FallbackName);
                    rules.Add(new
                    {
                        threshold = rule.Threshold,
                        thresholdLabel = rule.ThresholdLabel,
                        shortLabel = rule.ShortLabel,
                        repeating = rule.Repeating,
                        itemId = rule.ItemId,
                        name,
                        count = 1,
                        contents = DescribeGiftContents(rule.ItemId),
                    });
                    if (next == null && count < rule.Threshold)
                        next = rule;
                }
                if (next == null)
                {
                    foreach (var rule in family.BonusRules)
                    {
                        if (rule.Repeating)
                        {
                            next = rule;
                            break;
                        }
                    }
                }
                object nextInfo = null;
                if (next != null)
                {
                    var nextName = ResolveGiftItemName(next.ItemId, next.FallbackName);
                    nextInfo = new
                    {
                        threshold = next.Threshold,
                        thresholdLabel = next.ThresholdLabel,
                        shortLabel = next.ShortLabel,
                        repeating = next.Repeating,
                        itemId = next.ItemId,
                        name = nextName,
                        count = 1,
                        remaining = count < next.Threshold ? next.Threshold - count : 0,
                        contents = DescribeGiftContents(next.ItemId),
                    };
                }
                return new
                {
                    enabled = true,
                    kind = "tiered",
                    rules = rules.ToArray(),
                    next = nextInfo,
                    note = "多买多送按账号累计套数自动发放，每次奖励单独一封邮件。",
                    invitationsPerPackage = 0,
                    invitationCount = 0,
                };
            }

            if (family.InvitationsPerPackage > 0)
            {
                return new
                {
                    enabled = true,
                    kind = "invitations",
                    rules = Array.Empty<object>(),
                    next = (object)null,
                    note = "2016 国庆多买多送通过花篮邀请函兑换：每套礼包内已含「国庆节庆典邀请函」×"
                        + family.InvitationsPerPackage + "，累计套数按账号统计。",
                    invitationsPerPackage = family.InvitationsPerPackage,
                    invitationCount = count * family.InvitationsPerPackage,
                };
            }

            return new
            {
                enabled = false,
                kind = "none",
                rules = Array.Empty<object>(),
                next = (object)null,
                note = family.NoBonusNote ?? "该礼包官方无多买多送奖励。",
                invitationsPerPackage = 0,
                invitationCount = 0,
            };
        }

        public object GetGifts(int characterId)
        {
            if (!_pvfIndex.IsReady)
                return Error("PVF 物品索引还在构建中，请稍后重试");

            try
            {
                using var connection = new SqliteConnection(_config.ConnectionString);
                connection.Open();
                if (!TryLoadGiftCharacter(connection, null, characterId, out var accountId, out var job))
                    return Error("角色不存在: " + characterId);
                EnsureGiftTables(connection);

                var cera = LoadAccountCera(connection, null, accountId);
                var counts = LoadGiftCounts(connection, accountId);
                var coupons = BuildGiftCouponList(connection, characterId);
                var allVariants = BuildGiftVariantIndex();
                var labels = GiftJobLabels(job);
                var jobDisplay = labels.Length > 0 ? labels[0] : "职业" + job.ToString(CultureInfo.InvariantCulture);

                var families = new List<object>(GiftFamilyDefinitions.Length);
                foreach (var family in GiftFamilyDefinitions)
                {
                    var byTier = FindGiftVariantsForJob(allVariants, family.Key, job);
                    var variants = new List<object>();
                    if (byTier != null)
                    {
                        foreach (var tier in byTier.Keys.OrderBy(k => k))
                        {
                            var variant = byTier[tier];
                            variants.Add(new
                            {
                                tier = variant.Tier,
                                tierLabel = GiftTierLabel(variant.Tier),
                                itemId = variant.ItemId,
                                name = variant.Name,
                                jobLabel = variant.JobLabel,
                                price = variant.Price,
                                contents = DescribeGiftContents(variant.ItemId),
                                includedCoupons = DescribeGiftIncludedCoupons(variant.ItemId),
                            });
                        }
                    }
                    var available = variants.Count > 0;
                    var count = counts.TryGetValue(family.Key, out var storedCount) ? storedCount : 0;
                    families.Add(new
                    {
                        key = family.Key,
                        name = family.Name,
                        category = family.Category,
                        keyword = family.Keyword,
                        price = family.Price,
                        note = family.Note,
                        available,
                        unavailableReason = available ? null : "该礼包没有适用于当前职业（" + jobDisplay + "）的版本",
                        variants = variants.ToArray(),
                        count,
                        resetAvailable = count > 0,
                        multiBuy = BuildGiftMultiBuyInfo(family, count),
                    });
                }

                var onlineStatus = _onlineStatus.GetStatus(characterId);
                var purchaseAllowed = onlineStatus.Known && !onlineStatus.Online;
                var onlineNote = purchaseAllowed
                    ? "已检测到角色当前离线，可购买礼包；若背包中有适用优惠券，购买时可选择使用并按券面折扣结算。"
                    : onlineStatus.Known
                        ? "检测到角色当前在线，不能购买礼包：请先让角色返回选角界面（角色离线），页面会自动刷新为可购买。"
                        : "无法检测角色在线状态（" + (onlineStatus.Error ?? "未找到服务端日志 server.log")
                          + "），暂不能购买礼包，请确认服务端日志正常后重试。";

                return new
                {
                    success = true,
                    characterId,
                    accountId,
                    job,
                    jobLabel = jobDisplay,
                    cera,
                    families = families.ToArray(),
                    coupons,
                    onlineStatusKnown = onlineStatus.Known,
                    characterOnline = onlineStatus.Online,
                    onlineStatusError = onlineStatus.Error,
                    purchaseAllowed,
                    offlineRequired = true,
                    note = onlineNote,
                };
            }
            catch (SqliteException ex)
            {
                return Error("读取礼包数据失败: " + ex.Message);
            }
        }

        private List<GiftBonusRule> ResolveGiftBonuses(GiftFamilyDefinition family, int countAfter)
        {
            var result = new List<GiftBonusRule>();
            if (family.BonusRules == null)
                return result;
            foreach (var rule in family.BonusRules)
            {
                if (rule.Repeating ? countAfter >= rule.Threshold : countAfter == rule.Threshold)
                    result.Add(rule);
            }
            return result;
        }

        public object PurchaseGift(int characterId, string familyKey, int tier, string requestId)
            => PurchaseGift(characterId, familyKey, tier, requestId, false, null);

        public object PurchaseGift(
            int characterId,
            string familyKey,
            int tier,
            string requestId,
            bool useCoupon,
            int? couponItemId)
        {
            familyKey = (familyKey ?? string.Empty).Trim();
            requestId = (requestId ?? string.Empty).Trim();
            if (!GiftRequestIdPattern.IsMatch(requestId))
                return Error("发放请求编号无效，请刷新页面后重试");
            var family = FindGiftFamily(familyKey);
            if (family == null)
                return Error("礼包不存在: " + familyKey);
            if (!_pvfIndex.IsReady)
                return Error("PVF 物品索引还在构建中，请稍后重试");

            if (useCoupon && (!couponItemId.HasValue || couponItemId.Value <= 0))
                return Error("请选择要使用的优惠券，或选择不使用优惠券后重试");
            if (!useCoupon && couponItemId.GetValueOrDefault() > 0)
                return Error("优惠券请求参数不一致，请刷新页面后重试");

            GiftCouponDefinition coupon = null;
            var requestedCouponId = 0;
            if (useCoupon)
            {
                requestedCouponId = couponItemId.Value;
                coupon = FindGiftCouponDefinition(requestedCouponId);
                if (coupon == null)
                    return Error("优惠券不存在或暂不支持: " + requestedCouponId.ToString(CultureInfo.InvariantCulture));
                if (!GiftCouponAppliesToFamily(coupon, family.Key))
                {
                    return Error("「" + ResolveGiftItemName(coupon.ItemId, coupon.FallbackName)
                        + "」不能用于购买「" + family.Name + "」，该券仅适用于：" + coupon.ApplicableLabel);
                }
            }

            // 礼包与优惠券均可能触及角色主背包；在线角色的旧背包快照会在下次保存时覆盖
            // 数据库中的扣券结果，因此与花篮一致，必须自动确认角色离线后才允许购买。
            var offlineError = ValidateGiftCharacterOffline(characterId);
            if (offlineError != null)
                return Error(offlineError);

            try
            {
                using var connection = new SqliteConnection(_config.ConnectionString);
                connection.Open();
                EnsureGiftTables(connection);
                using var transaction = connection.BeginTransaction();

                // 同一请求编号重放: 直接返回已成功的原结果, 不重复扣费/扣券/发奖
                using (var replayCommand = connection.CreateCommand())
                {
                    replayCommand.Transaction = transaction;
                    replayCommand.CommandText = @"
SELECT character_id, family_key, tier, coupon_item_id, result_json
FROM gm_gift_orders
WHERE request_id=@rid
LIMIT 1;";
                    replayCommand.Parameters.AddWithValue("@rid", requestId);
                    using var reader = replayCommand.ExecuteReader();
                    if (reader.Read())
                    {
                        var storedCharacterId = reader.GetInt32(0);
                        var storedFamilyKey = reader.GetString(1);
                        var storedTier = reader.GetInt32(2);
                        var storedCouponId = reader.GetInt32(3);
                        var storedJson = reader.GetString(4);
                        reader.Close();
                        if (storedCharacterId != characterId
                            || !string.Equals(storedFamilyKey, family.Key, StringComparison.Ordinal)
                            || storedTier != tier
                            || storedCouponId != requestedCouponId)
                            return Error("同一请求编号已用于其他礼包购买，请刷新页面后重试");
                        if (JsonNode.Parse(storedJson) is JsonObject replayResult)
                        {
                            replayResult["replayed"] = true;
                            return replayResult;
                        }
                        return Error("礼包订单记录损坏，请刷新页面后重试");
                    }
                }

                if (!TryLoadGiftCharacter(connection, transaction, characterId, out var accountId, out var job))
                    return Error("角色不存在: " + characterId);

                var byTier = FindGiftVariantsForJob(BuildGiftVariantIndex(), family.Key, job);
                GiftVariantInfo variant = null;
                if (byTier == null || !byTier.TryGetValue(tier, out variant) || variant == null)
                    return Error("当前职业无法购买该礼包或所选颜色不存在，请刷新页面后重试");
                var originalPrice = variant.Price;
                var discountAmount = coupon == null
                    ? 0
                    : checked(originalPrice * coupon.DiscountPercent / 100);
                var price = originalPrice - discountAmount;
                if (price < 0)
                    price = 0;

                var couponName = coupon == null
                    ? null
                    : ResolveGiftItemName(coupon.ItemId, coupon.FallbackName);
                var couponCountBefore = 0;
                if (coupon != null)
                {
                    couponCountBefore = _inventory.CountByTemplateId(
                        connection,
                        transaction,
                        characterId,
                        coupon.ItemId,
                        InventoryListType.Main);
                    if (couponCountBefore < 1)
                    {
                        return Error("背包中没有「" + couponName + "」或数量不足，请刷新页面后重试");
                    }
                }

                var ceraBefore = LoadAccountCera(connection, transaction, accountId);
                var priceDetail = discountAmount > 0
                    ? price.ToString(CultureInfo.InvariantCulture)
                        + " 点券（原价 " + originalPrice.ToString(CultureInfo.InvariantCulture)
                        + "，优惠券立减 " + discountAmount.ToString(CultureInfo.InvariantCulture) + "）"
                    : price.ToString(CultureInfo.InvariantCulture) + " 点券";
                if (ceraBefore < price)
                    return Error("点券不足：购买「" + family.Name + "」需要 "
                        + priceDetail + "，当前账号点券为 "
                        + ceraBefore.ToString(CultureInfo.InvariantCulture));

                var offlineErrorAtWrite = ValidateGiftCharacterOffline(characterId);
                if (offlineErrorAtWrite != null)
                    return Error(offlineErrorAtWrite);

                var couponCountAfter = couponCountBefore;
                if (coupon != null)
                {
                    if (!_inventory.TryRemoveByTemplateId(
                            connection,
                            transaction,
                            characterId,
                            accountId,
                            coupon.ItemId,
                            1,
                            out _,
                            out _,
                            InventoryListType.Main))
                    {
                        return Error("扣除「" + couponName + "」失败：当前角色背包数量不足，请刷新页面后重试");
                    }
                    couponCountAfter = couponCountBefore - 1;
                }

                if (!CurrencyService.TrySpendCera(connection, transaction, characterId, price))
                {
                    var latest = LoadAccountCera(connection, transaction, accountId);
                    return Error("点券不足：购买「" + family.Name + "」需要 "
                        + priceDetail + "，当前账号点券为 "
                        + latest.ToString(CultureInfo.InvariantCulture));
                }

                var countBefore = LoadGiftCount(connection, transaction, accountId, family.Key);
                var countAfter = checked(countBefore + 1);
                UpsertGiftCount(connection, transaction, accountId, family.Key, countAfter);

                // 礼包本体按整包 1 件发放(单封邮件), 不拆分内容物；
                // 礼包内的优惠券随整包由玩家开启后获得，这里不再额外补发，避免重复赠券。
                var packageMail = _systemMail.SendItemGrant(
                    characterId,
                    accountId,
                    variant.ItemId,
                    1,
                    new ItemGrantOptions(),
                    requestId + ":pkg",
                    variant.Name,
                    connection,
                    transaction);
                if (!packageMail.Success)
                    return Error(packageMail.Error ?? "礼包邮件发放失败");

                // 多买多送: 每次最多一档, 单独一封邮件
                var bonusesToSend = ResolveGiftBonuses(family, countAfter);
                var bonusInfos = new List<object>(bonusesToSend.Count);
                var bonusMessageIds = new List<long>(bonusesToSend.Count);
                for (var index = 0; index < bonusesToSend.Count; index++)
                {
                    var rule = bonusesToSend[index];
                    var bonusName = ResolveGiftItemName(rule.ItemId, rule.FallbackName);
                    var bonusMail = _systemMail.SendItemGrant(
                        characterId,
                        accountId,
                        rule.ItemId,
                        1,
                        new ItemGrantOptions(),
                        requestId + ":b" + index.ToString(CultureInfo.InvariantCulture),
                        bonusName,
                        connection,
                        transaction);
                    if (!bonusMail.Success)
                        return Error("多买多送奖励邮件发放失败: " + (bonusMail.Error ?? "未知错误"));
                    bonusInfos.Add(new
                    {
                        itemId = rule.ItemId,
                        name = bonusName,
                        count = 1,
                        threshold = rule.Threshold,
                        thresholdLabel = rule.ThresholdLabel,
                    });
                    bonusMessageIds.Add(bonusMail.MessageId);
                }

                var ceraAfter = LoadAccountCera(connection, transaction, accountId);
                var result = new
                {
                    success = true,
                    replayed = false,
                    characterId,
                    accountId,
                    familyKey = family.Key,
                    familyName = family.Name,
                    tier = variant.Tier,
                    itemId = variant.ItemId,
                    itemName = variant.Name,
                    originalPrice,
                    discountAmount,
                    price,
                    couponUsed = coupon != null,
                    couponItemId = coupon == null ? (int?)null : coupon.ItemId,
                    couponName,
                    couponDiscountPercent = coupon == null ? 0 : coupon.DiscountPercent,
                    couponDiscountLabel = coupon == null ? null : GiftCouponDiscountLabel(coupon.DiscountPercent),
                    couponCountBefore,
                    couponCountAfter,
                    includedCoupons = DescribeGiftIncludedCoupons(variant.ItemId),
                    ceraBefore,
                    ceraAfter,
                    countBefore,
                    countAfter,
                    bonuses = bonusInfos.ToArray(),
                    packageMessageId = packageMail.MessageId,
                    bonusMessageIds = bonusMessageIds.ToArray(),
                };

                using (var insert = connection.CreateCommand())
                {
                    insert.Transaction = transaction;
                    insert.CommandText = @"
INSERT INTO gm_gift_orders
(request_id, account_id, character_id, family_key, tier, item_template_id, price,
 original_price, discount_amount, coupon_item_id, coupon_discount_percent,
 count_before, count_after, result_json, created_at)
VALUES (@rid, @aid, @cid, @family, @tier, @item, @price,
        @originalPrice, @discountAmount, @couponId, @couponPercent,
        @before, @after, @json, @ts);";
                    insert.Parameters.AddWithValue("@rid", requestId);
                    insert.Parameters.AddWithValue("@aid", accountId);
                    insert.Parameters.AddWithValue("@cid", characterId);
                    insert.Parameters.AddWithValue("@family", family.Key);
                    insert.Parameters.AddWithValue("@tier", variant.Tier);
                    insert.Parameters.AddWithValue("@item", variant.ItemId);
                    insert.Parameters.AddWithValue("@price", price);
                    insert.Parameters.AddWithValue("@originalPrice", originalPrice);
                    insert.Parameters.AddWithValue("@discountAmount", discountAmount);
                    insert.Parameters.AddWithValue("@couponId", requestedCouponId);
                    insert.Parameters.AddWithValue("@couponPercent", coupon == null ? 0 : coupon.DiscountPercent);
                    insert.Parameters.AddWithValue("@before", countBefore);
                    insert.Parameters.AddWithValue("@after", countAfter);
                    insert.Parameters.AddWithValue("@json", JsonSerializer.Serialize(result));
                    insert.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    insert.ExecuteNonQuery();
                }

                transaction.Commit();
                return result;
            }
            catch (SqliteException ex)
            {
                return Error("礼包购买写入数据库失败: " + ex.Message);
            }
            catch (OverflowException)
            {
                return Error("累计购买次数超出范围");
            }
        }

        public object ResetGifts(int characterId, string familyKey)
        {
            int accountId;
            if (!TryGetAccountId(characterId, out accountId))
                return Error("角色不存在: " + characterId);

            familyKey = (familyKey ?? string.Empty).Trim();
            var resetAll = familyKey.Length == 0
                || string.Equals(familyKey, "all", StringComparison.OrdinalIgnoreCase);
            GiftFamilyDefinition family = null;
            if (!resetAll)
            {
                family = FindGiftFamily(familyKey);
                if (family == null)
                    return Error("礼包不存在: " + familyKey);
            }

            try
            {
                using var connection = new SqliteConnection(_config.ConnectionString);
                connection.Open();
                EnsureGiftTables(connection);
                using var command = connection.CreateCommand();
                command.CommandText = resetAll
                    ? "DELETE FROM gm_gift_purchases WHERE account_id=@aid;"
                    : "DELETE FROM gm_gift_purchases WHERE account_id=@aid AND family_key=@family;";
                command.Parameters.AddWithValue("@aid", accountId);
                if (!resetAll)
                    command.Parameters.AddWithValue("@family", family.Key);
                var cleared = command.ExecuteNonQuery();
                return new
                {
                    success = true,
                    characterId,
                    accountId,
                    resetAll,
                    familyKey = resetAll ? null : family.Key,
                    familyName = resetAll ? null : family.Name,
                    clearedFamilies = cleared,
                    message = resetAll
                        ? "已重置本账号全部礼包累计次数（不退还点券，不影响已发放的邮件）"
                        : "已重置「" + family.Name + "」在本账号的累计次数（不退还点券，不影响已发放的邮件）",
                };
            }
            catch (SqliteException ex)
            {
                return Error("重置礼包累计失败: " + ex.Message);
            }
        }

        private static bool TryLoadGiftCharacter(
            SqliteConnection connection,
            SqliteTransaction transaction,
            int characterId,
            out int accountId,
            out int job)
        {
            accountId = 0;
            job = 0;
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
SELECT account_id, job
FROM characters
WHERE character_id=@cid AND delete_flag=0
LIMIT 1;";
            command.Parameters.AddWithValue("@cid", characterId);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return false;
            accountId = reader.GetInt32(0);
            job = reader.GetInt32(1);
            return true;
        }

        private static void EnsureGiftTables(SqliteConnection connection)
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
CREATE TABLE IF NOT EXISTS gm_gift_purchases (
    account_id INTEGER NOT NULL,
    family_key TEXT NOT NULL,
    count INTEGER NOT NULL DEFAULT 0,
    updated_at INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (account_id, family_key)
);
CREATE TABLE IF NOT EXISTS gm_gift_orders (
    request_id TEXT NOT NULL PRIMARY KEY,
    account_id INTEGER NOT NULL,
    character_id INTEGER NOT NULL,
    family_key TEXT NOT NULL,
    tier INTEGER NOT NULL,
    item_template_id INTEGER NOT NULL,
    price INTEGER NOT NULL,
    original_price INTEGER NOT NULL DEFAULT 0,
    discount_amount INTEGER NOT NULL DEFAULT 0,
    coupon_item_id INTEGER NOT NULL DEFAULT 0,
    coupon_discount_percent INTEGER NOT NULL DEFAULT 0,
    count_before INTEGER NOT NULL,
    count_after INTEGER NOT NULL,
    result_json TEXT NOT NULL,
    created_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_gm_gift_orders_account
    ON gm_gift_orders(account_id, family_key);
";
                command.ExecuteNonQuery();
            }

            // 兼容旧库: 为早期 gm_gift_orders 补上优惠券与折扣审计列
            EnsureGiftOrderColumn(connection, "original_price", "INTEGER NOT NULL DEFAULT 0");
            EnsureGiftOrderColumn(connection, "discount_amount", "INTEGER NOT NULL DEFAULT 0");
            EnsureGiftOrderColumn(connection, "coupon_item_id", "INTEGER NOT NULL DEFAULT 0");
            EnsureGiftOrderColumn(connection, "coupon_discount_percent", "INTEGER NOT NULL DEFAULT 0");

            using (var backfill = connection.CreateCommand())
            {
                backfill.CommandText = @"
UPDATE gm_gift_orders
SET original_price=price
WHERE original_price=0 AND price<>0;";
                backfill.ExecuteNonQuery();
            }
        }

        private static void EnsureGiftOrderColumn(
            SqliteConnection connection,
            string columnName,
            string columnDefinition)
        {
            using (var check = connection.CreateCommand())
            {
                check.CommandText = "PRAGMA table_info(gm_gift_orders);";
                using var reader = check.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(1)
                        && string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                        return;
                }
            }

            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE gm_gift_orders ADD COLUMN " + columnName + " " + columnDefinition + ";";
            alter.ExecuteNonQuery();
        }

        private static int LoadAccountCera(SqliteConnection connection, SqliteTransaction transaction, int accountId)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT cera FROM accounts WHERE account_id=@aid LIMIT 1;";
            command.Parameters.AddWithValue("@aid", accountId);
            var value = command.ExecuteScalar();
            if (value == null || value == DBNull.Value)
                return 0;
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        private static Dictionary<string, int> LoadGiftCounts(SqliteConnection connection, int accountId)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT family_key, count FROM gm_gift_purchases WHERE account_id=@aid;";
            command.Parameters.AddWithValue("@aid", accountId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0))
                    continue;
                result[reader.GetString(0)] = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
            }
            return result;
        }

        private static int LoadGiftCount(SqliteConnection connection, SqliteTransaction transaction, int accountId, string familyKey)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT count FROM gm_gift_purchases WHERE account_id=@aid AND family_key=@family LIMIT 1;";
            command.Parameters.AddWithValue("@aid", accountId);
            command.Parameters.AddWithValue("@family", familyKey);
            var value = command.ExecuteScalar();
            if (value == null || value == DBNull.Value)
                return 0;
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        private static void UpsertGiftCount(
            SqliteConnection connection,
            SqliteTransaction transaction,
            int accountId,
            string familyKey,
            int count)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
INSERT INTO gm_gift_purchases (account_id, family_key, count, updated_at)
VALUES (@aid, @family, @count, @ts)
ON CONFLICT(account_id, family_key) DO UPDATE SET
    count=excluded.count,
    updated_at=excluded.updated_at;";
            command.Parameters.AddWithValue("@aid", accountId);
            command.Parameters.AddWithValue("@family", familyKey);
            command.Parameters.AddWithValue("@count", count);
            command.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            command.ExecuteNonQuery();
        }
    }
}
