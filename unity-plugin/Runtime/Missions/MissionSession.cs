using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace UnityMCP.Missions
{
    // One finite-domain fact per resource makes exclusive ownership structural.
    // Rules contain data only. They never name methods or execute expressions.
    [Serializable]
    public sealed class MissionFact
    {
        public string id;
        public string[] choices;
        public string initial;
    }

    [Serializable]
    public struct MissionValue
    {
        public string key;
        public string value;

        public MissionValue(string key, string value)
        {
            this.key = key;
            this.value = value;
        }
    }

    [Serializable]
    public sealed class MissionAction
    {
        public string id;
        public string label;
        public string actor;
        public int ticks;
        public int risk;
        public MissionValue[] requires;
        public MissionValue[] changes;
    }

    [Serializable]
    public sealed class MissionExclusion
    {
        public string id;
        public MissionValue[] when;
    }

    [Serializable]
    public sealed class MissionRules
    {
        public string id;
        public int revision;
        public int deadline;
        public MissionFact[] facts;
        public MissionAction[] actions;
        public MissionExclusion[] forbidden;
        public MissionValue[] goal;
    }

    [Serializable]
    public sealed class MissionSave
    {
        public int format;
        public string mission;
        public string fingerprint;
        public int tick;
        public long sequence;
        public MissionValue[] values;
    }

    public sealed partial class MissionSession
    {
        const int MaxSaveSize = 65536;
        static readonly Regex Name = new Regex(@"\A[a-z][a-z0-9_]{0,31}\z", RegexOptions.CultureInvariant);
        readonly MissionRules rules;
        readonly Dictionary<string, int> indices = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly Dictionary<string, MissionAction> actions = new Dictionary<string, MissionAction>(StringComparer.Ordinal);
        string[] current;

        public string Fingerprint { get; }
        // Never serialize the live command generation. A checkpoint may rewind
        // the sequence to one that has already accepted an earlier request.
        public string Generation { get; private set; } = Guid.NewGuid().ToString("N");
        public string Id => rules.id;
        public int Tick { get; private set; }
        public long Sequence { get; private set; }
        public bool Won => Matches(current, rules.goal);
        public string RulesJson => JsonUtility.ToJson(rules);
        public string this[string key] => current[indices[key]];

        public MissionSession(MissionRules source)
        {
            Require(source != null, "A mission definition is required.");
            string json = JsonUtility.ToJson(source);
            Require(json.Length <= 131072, "Mission rules exceed 128 KiB of JSON text.");
            // Sessions are isolated from Inspector edits and other sessions.
            rules = JsonUtility.FromJson<MissionRules>(json);
            Validate();
            current = rules.facts.Select(f => f.initial).ToArray();
            Require(Violation(current) == null, "The starting state violates an invariant.");
            // Unity can normalize omitted strings and arrays on import.
            Fingerprint = Digest(RulesJson);
        }

        public static string Digest(string text)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
        }

        static void Require(bool ok, string error)
        {
            if (!ok) throw new ArgumentException(error);
        }

        static bool ValidId(string s) => s != null && Name.IsMatch(s);

        void Validate()
        {
            Require(ValidId(rules.id) && rules.revision >= 1, "Use a mission identifier and a positive revision.");
            Require(rules.deadline >= 0 && rules.deadline <= 1000000, "deadline must be 0 (unlimited) to 1000000 ticks.");
            Require(rules.facts != null && rules.facts.Length >= 1 && rules.facts.Length <= 48, "Provide 1 to 48 facts.");
            foreach (var fact in rules.facts)
            {
                Require(fact != null && ValidId(fact.id) && !indices.ContainsKey(fact.id), "Fact IDs must be unique identifiers.");
                Require(fact.choices != null && fact.choices.Length >= 2 && fact.choices.Length <= 32 &&
                    fact.choices.All(ValidId) && fact.choices.Distinct().Count() == fact.choices.Length &&
                    fact.choices.Contains(fact.initial), "Invalid choices or initial value for " + fact.id + ".");
                indices.Add(fact.id, indices.Count);
            }
            ValidateTerms(rules.goal, "goal", false);
            Require(rules.actions != null && rules.actions.Length >= 1 && rules.actions.Length <= 96, "Provide 1 to 96 actions.");
            foreach (var a in rules.actions)
            {
                Require(a != null && ValidId(a.id) && !actions.ContainsKey(a.id), "Action IDs must be unique identifiers.");
                Require(string.IsNullOrEmpty(a.actor) || ValidId(a.actor), "Invalid actor on " + a.id + ".");
                Require(!string.IsNullOrWhiteSpace(a.label) && a.label.Length <= 96 && !a.label.Any(char.IsControl),
                    "Provide a short display label for " + a.id + ".");
                Require(a.ticks >= 1 && a.ticks <= 10000 && a.risk >= 0 && a.risk <= 10000, "Invalid cost for " + a.id + ".");
                ValidateTerms(a.requires, a.id + ".requires", true);
                ValidateTerms(a.changes, a.id + ".changes", false);
                actions.Add(a.id, a);
            }
            if (rules.forbidden == null) rules.forbidden = Array.Empty<MissionExclusion>();
            var exclusions = new HashSet<string>();
            Require(rules.forbidden.Length <= 48, "At most 48 exclusions are supported.");
            foreach (var e in rules.forbidden)
            {
                Require(e != null && ValidId(e.id) && exclusions.Add(e.id), "Exclusion IDs must be unique identifiers.");
                ValidateTerms(e.when, e.id + ".when", false);
            }
        }

        void ValidateTerms(MissionValue[] terms, string where, bool allowEmpty)
        {
            if (allowEmpty && terms == null) return;
            Require(terms != null && (allowEmpty || terms.Length > 0) && terms.Length <= indices.Count, "Invalid fact count at " + where + ".");
            var seen = new HashSet<string>();
            foreach (var term in terms)
            {
                Require(term.key != null && indices.ContainsKey(term.key) && seen.Add(term.key), "Unknown or repeated fact at " + where + ".");
                Require(rules.facts[indices[term.key]].choices.Contains(term.value), "Invalid value for " + term.key + " at " + where + ".");
            }
        }

        bool Matches(string[] state, MissionValue[] terms)
        {
            if (terms != null)
                foreach (var t in terms) if (state[indices[t.key]] != t.value) return false;
            return true;
        }

        string Violation(string[] state)
        {
            foreach (var e in rules.forbidden) if (Matches(state, e.when)) return e.id;
            return null;
        }

        bool TryNext(string[] state, int tick, MissionAction a, out string[] next, out string reason)
        {
            next = null;
            if (Matches(state, rules.goal)) { reason = "completed"; return false; }
            if (!Matches(state, a.requires)) { reason = "prerequisite"; return false; }
            if (tick > (rules.deadline == 0 ? int.MaxValue : rules.deadline) - a.ticks) { reason = "deadline"; return false; }
            next = (string[])state.Clone();
            bool changed = false;
            foreach (var t in a.changes)
            {
                int i = indices[t.key];
                changed |= next[i] != t.value;
                next[i] = t.value;
            }
            if (!changed) { reason = "no_change"; return false; }
            reason = Violation(next);
            return reason == null;
        }

        public string[] ActionIds(string actor = "") => rules.actions
            .Where(a => string.IsNullOrEmpty(a.actor) || a.actor == actor).Select(a => a.id).ToArray();

        public string[] Available(string actor = "")
        {
            var result = new List<string>();
            foreach (var a in rules.actions)
                if ((string.IsNullOrEmpty(a.actor) || a.actor == actor) && TryNext(current, Tick, a, out _, out _))
                    result.Add(a.id);
            return result.ToArray();
        }

        public string Label(string actionId) => actions[actionId].label;

        public bool TryApply(string actionId, string actor, long expectedSequence, out string reason)
        {
            if (Sequence != expectedSequence) { reason = "stale_sequence"; return false; }
            if (actionId == null || !actions.TryGetValue(actionId, out var a)) { reason = "unknown_action"; return false; }
            if (!string.IsNullOrEmpty(a.actor) && a.actor != actor) { reason = "wrong_actor"; return false; }
            if (!TryNext(current, Tick, a, out var next, out reason)) return false;
            current = next;
            Tick += a.ticks;
            Sequence++;
            return true;
        }

        public MissionSave Snapshot()
        {
            var values = new MissionValue[current.Length];
            for (int i = 0; i < current.Length; i++) values[i] = new MissionValue(rules.facts[i].id, current[i]);
            return new MissionSave { format = 1, mission = Id, fingerprint = Fingerprint, tick = Tick, sequence = Sequence, values = values };
        }

        public string Save() => JsonUtility.ToJson(Snapshot());

        // Restore validates an entire candidate before replacing any live value.
        public void Restore(string json)
        {
            Require(!string.IsNullOrEmpty(json) && json.Length <= MaxSaveSize, "Invalid save length.");
            // FromJson would silently default omitted clocks to a legal initial state.
            var saved = new MissionSave { tick = -1, sequence = -1 };
            JsonUtility.FromJsonOverwrite(json, saved);
            Require(saved.format == 1 && saved.mission == Id && saved.fingerprint == Fingerprint, "Save belongs to a different mission or revision.");
            Require(saved.tick >= 0 && (rules.deadline == 0 || saved.tick <= rules.deadline) &&
                saved.sequence >= 0 && saved.sequence <= saved.tick &&
                saved.tick >= saved.sequence * rules.actions.Min(a => a.ticks) &&
                saved.tick <= saved.sequence * rules.actions.Max(a => a.ticks), "Invalid save clock.");
            ValidateTerms(saved.values, "save", false);
            var next = new string[current.Length];
            foreach (var v in saved.values) next[indices[v.key]] = v.value;
            for (int i = 0; i < next.Length; i++)
                Require(next[i] != null, "Save is missing fact " + rules.facts[i].id + ".");
            string violation = Violation(next);
            Require(violation == null, "Save violates " + violation + ".");
            if (saved.sequence == 0)
                Require(rules.facts.Select(f => f.initial).SequenceEqual(next), "Noninitial save at tick zero.");
            current = next;
            Tick = saved.tick;
            Sequence = saved.sequence;
            Generation = Guid.NewGuid().ToString("N");
        }
    }
}
