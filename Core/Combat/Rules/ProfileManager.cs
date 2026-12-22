using ExileCore2;
using ExileCore2.Shared.Nodes;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;

namespace CombatAgent.Core.Combat.Rules
{
    public class ProfileManager
    {
        private readonly string _profilesDir;

        private static readonly JsonSerializerSettings JsonSettings = new()
        {
            Formatting = Formatting.Indented,
        };

        private static readonly List<string> AppliesToValues =
            new() { "All", "Normal", "Elite" };

        private static readonly List<string> ShapeValues =
            new() { "None", "Line", "Cone", "CircleSelf", "CircleTarget", "CircleAhead" };

        private static readonly List<string> AimModeValues =
            new() { "Entity", "Lead" };

        public ProfileManager(string profilesDir)
        {
            _profilesDir = profilesDir;
            Directory.CreateDirectory(profilesDir);
        }

        public List<string> GetProfileNames()
        {
            try
            {
                return Directory.GetFiles(_profilesDir, "*.json")
                    .Select(Path.GetFileNameWithoutExtension)
                    .OrderBy(n => n)
                    .ToList();
            }
            catch { return new List<string>(); }
        }

        // Clears target and populates it from the named JSON profile.
        // Returns the raw JSON that was loaded (used as the auto-save baseline).
        public string Load(string name, ContentNode<RuleGroup> target)
        {
            var path = ProfilePath(name);
            if (!File.Exists(path))
            {
                DebugWindow.LogError($"[ProfileManager] Profile not found: {path}");
                return null;
            }

            var json = File.ReadAllText(path);
            var dto = JsonConvert.DeserializeObject<ProfileDto>(json);
            if (dto == null) return null;

            target.Content.Clear();

            foreach (var gDto in dto.RuleGroups ?? new List<RuleGroupDto>())
            {
                var group = new RuleGroup
                {
                    GroupName      = new TextNode(gDto.Name ?? "Group"),
                    Enabled        = new ToggleNode(gDto.Enabled),
                    LocationFilter = new TextNode(gDto.LocationFilter ?? ""),
                };

                foreach (var rDto in gDto.Rules ?? new List<SkillRuleDto>())
                {
                    group.Rules.Content.Add(new SkillRule
                    {
                        Enabled           = new ToggleNode(rDto.Enabled),
                        Priority          = new RangeNode<int>(rDto.Priority, -100, 500),
                        SkillName         = new TextNode(rDto.SkillName  ?? ""),
                        Condition         = new TextNode(rDto.Condition  ?? "Always"),
                        TargetMode        = new TextNode(rDto.TargetMode ?? "LogicalTarget"),
                        AppliesTo         = new ListNode { Values = new List<string>(AppliesToValues), Value = rDto.AppliesTo ?? "All" },
                        TargetWeightBonus = new RangeNode<float>(rDto.TargetWeightBonus, 0f, 50f),
                        AimLerp           = new RangeNode<float>(rDto.AimLerp, 0f, 1f),
                        AimPullback       = new RangeNode<float>(rDto.AimPullback, 0f, 500f),
                        Shape             = new ListNode { Values = new List<string>(ShapeValues), Value = rDto.Shape ?? "None" },
                        Length            = new RangeNode<float>(rDto.Length, 0f, 200f),
                        Width             = new RangeNode<float>(rDto.Width, 0f, 100f),
                        Angle             = new RangeNode<float>(rDto.Angle, 0f, 360f),
                        Radius            = new RangeNode<float>(rDto.Radius, 0f, 200f),
                        AimObjectPath     = new TextNode(rDto.AimObjectPath ?? ""),
                        MinHits           = new RangeNode<int>(rDto.MinHits, 0, 50),
                        EliteWeight       = new RangeNode<float>(rDto.EliteWeight, 1f, 20f),
                        ReleaseAtAnimationStage = new RangeNode<int>(rDto.ReleaseAtAnimationStage, 0, 100),
                        ReleaseBuff       = new TextNode(rDto.ReleaseBuff ?? ""),
                        ReleaseAtBuffCharges = new RangeNode<int>(rDto.ReleaseAtBuffCharges, 0, 100),
                        CanInterrupt      = new ToggleNode(rDto.CanInterrupt),
                        NoAim             = new ToggleNode(rDto.NoAim),
                        AimMode           = new ListNode { Values = new List<string>(AimModeValues), Value = rDto.AimMode ?? "Entity" },
                        AimDelayMs        = new RangeNode<int>(rDto.AimDelayMs, 0, 3000),
                        TravelSpeed       = new RangeNode<float>(rDto.TravelSpeed, 0f, 1000f),
                        MaxLead           = new RangeNode<float>(rDto.MaxLead, 0f, 200f),
                    });
                }

                target.Content.Add(group);
            }

            DebugWindow.LogMsg($"[ProfileManager] Loaded \"{name}\" ({target.Content.Count} groups)");
            return json;
        }

        // Serializes the current ContentNode state to JSON and writes it to disk.
        // Returns the serialized JSON string (caller uses it as the new auto-save baseline).
        public string Save(string name, ContentNode<RuleGroup> source)
        {
            var json = Serialize(name, source);
            try
            {
                File.WriteAllText(ProfilePath(name), json);
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[ProfileManager] Save failed: {ex.Message}");
            }
            return json;
        }

        // Serializes to JSON string without writing to disk (used for change detection).
        public string Serialize(string name, ContentNode<RuleGroup> source)
        {
            var dto = new ProfileDto
            {
                Name = name,
                RuleGroups = source.Content.Select(g => new RuleGroupDto
                {
                    Name           = g.GroupName.Value,
                    Enabled        = g.Enabled.Value,
                    LocationFilter = g.LocationFilter.Value,
                    Rules          = g.Rules.Content.Select(r => new SkillRuleDto
                    {
                        Enabled           = r.Enabled.Value,
                        Priority          = r.Priority.Value,
                        SkillName         = r.SkillName.Value,
                        Condition         = r.Condition.Value,
                        TargetMode        = r.TargetMode.Value,
                        AppliesTo         = r.AppliesTo.Value,
                        TargetWeightBonus = r.TargetWeightBonus.Value,
                        AimLerp           = r.AimLerp.Value,
                        AimPullback       = r.AimPullback.Value,
                        Shape             = r.Shape.Value,
                        Length            = r.Length.Value,
                        Width             = r.Width.Value,
                        Angle             = r.Angle.Value,
                        Radius            = r.Radius.Value,
                        AimObjectPath     = r.AimObjectPath.Value,
                        MinHits           = r.MinHits.Value,
                        EliteWeight       = r.EliteWeight.Value,
                        ReleaseAtAnimationStage = r.ReleaseAtAnimationStage.Value,
                        ReleaseBuff       = r.ReleaseBuff.Value,
                        ReleaseAtBuffCharges = r.ReleaseAtBuffCharges.Value,
                        CanInterrupt      = r.CanInterrupt.Value,
                        NoAim             = r.NoAim.Value,
                        AimMode           = r.AimMode.Value,
                        AimDelayMs        = r.AimDelayMs.Value,
                        TravelSpeed       = r.TravelSpeed.Value,
                        MaxLead           = r.MaxLead.Value,
                    }).ToList(),
                }).ToList(),
            };

            return JsonConvert.SerializeObject(dto, JsonSettings);
        }

        // Raw text of the profile file, or null if it cannot be read. Lets callers tell whether the
        // file was changed on disk since they loaded or last wrote it.
        public string ReadRaw(string name)
        {
            try
            {
                var path = ProfilePath(name);
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch { return null; }
        }

        private string ProfilePath(string name) =>
            Path.Combine(_profilesDir, $"{name}.json");

        // ---- DTOs ----

        private class ProfileDto
        {
            public string Name { get; set; }
            public List<RuleGroupDto> RuleGroups { get; set; }
        }

        private class RuleGroupDto
        {
            public string Name           { get; set; } = "Group";
            public bool   Enabled        { get; set; } = true;
            public string LocationFilter { get; set; } = "";
            public List<SkillRuleDto> Rules { get; set; }
        }

        private class SkillRuleDto
        {
            // Defaults to true so profiles written before this field existed keep working.
            public bool   Enabled           { get; set; } = true;
            public int    Priority          { get; set; }
            public string SkillName         { get; set; } = "";
            public string Condition         { get; set; } = "Always";
            public string TargetMode        { get; set; } = "LogicalTarget";
            public string AppliesTo         { get; set; } = "All";
            public float  TargetWeightBonus { get; set; }

            // Default to aiming straight at the entity, so profiles written before these
            // fields existed keep their original behaviour.
            public float  AimLerp           { get; set; } = 1f;
            public float  AimPullback       { get; set; }

            // Skill footprint. Shape "None" keeps profiles written before these fields existed unchanged.
            public string Shape             { get; set; } = "None";
            public float  Length            { get; set; } = 40f;
            public float  Width             { get; set; } = 10f;
            public float  Angle             { get; set; } = 90f;
            public float  Radius            { get; set; } = 20f;
            public string AimObjectPath     { get; set; } = "";
            public int    MinHits           { get; set; }
            public float  EliteWeight       { get; set; } = 3f;

            // 0 = off, so profiles written before this field existed are unchanged.
            public int    ReleaseAtAnimationStage { get; set; }

            // Buff-charge release for channels (Volcano: volcano_stage, 3). 0 = off.
            public string ReleaseBuff { get; set; } = "";
            public int    ReleaseAtBuffCharges { get; set; }

            // false = waits for the current cast like every other rule.
            public bool   CanInterrupt      { get; set; }

            // Written only when on, so saving does not add the field to every rule of every profile.
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
            public bool   NoAim             { get; set; }

            // Leading moving targets. Like NoAim, written only when they differ from the defaults,
            // so profiles that never use Lead stay as they are on disk.
            [DefaultValue("Entity"), JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
            public string AimMode           { get; set; } = "Entity";
            [DefaultValue(250), JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
            public int    AimDelayMs        { get; set; } = 250;
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
            public float  TravelSpeed       { get; set; }
            [DefaultValue(30f), JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
            public float  MaxLead           { get; set; } = 30f;
        }
    }
}
