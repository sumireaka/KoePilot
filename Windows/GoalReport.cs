using System;
using System.Collections.Generic;
using System.Linq;

namespace KoePilot.Windows
{
    // Port of macOS AirCue v0.6.0 GoalReport / GoalChecklistState:
    // - The first done report listing outcomes pins the item checklist for the
    //   run (resume/retry keeps the pinned list).
    // - Every following done must keep the same outcomes, supply one distinct
    //   visible proof per outcome and have no remaining work.
    // - On success the proofs become the action evidence used by receipts.
    internal sealed class GoalChecklist
    {
        readonly List<string> outcomes = new List<string>();

        internal bool HasOutcomes { get { return outcomes.Count > 0; } }
        internal IList<string> Outcomes { get { return outcomes.AsReadOnly(); } }

        internal void Reset(IEnumerable<string> restored = null)
        {
            outcomes.Clear();
            if (restored != null) outcomes.AddRange(restored);
        }

        internal string Check(AgentAction action)
        {
            if (action == null || action.Kind != "done") return null;
            if (outcomes.Count == 0 && action.Outcomes != null && action.Outcomes.Length > 0)
            {
                var proposed = new List<string>();
                foreach (string item in action.Outcomes)
                {
                    string clean = (item ?? "").Trim();
                    if (clean.Length == 0 || clean.Length > 120) return "逐项验收清单格式无效，请重新列出全部要求。";
                    if (proposed.Contains(clean)) return "逐项验收清单包含重复项目，请合并后再提交。";
                    proposed.Add(clean);
                }
                outcomes.AddRange(proposed);
            }
            if (outcomes.Count == 0) return null;
            if (!String.IsNullOrWhiteSpace(action.Remaining))
                return "仍有未完成事项：" + action.Remaining.Trim() + "。请先完成，或在确认已经全部完成时从 remaining 中移除。";
            if (action.Outcomes != null && action.Outcomes.Length > 0)
            {
                var proposed = action.Outcomes.Select(x => (x ?? "").Trim()).ToArray();
                if (proposed.Length != outcomes.Count || !proposed.SequenceEqual(outcomes, StringComparer.Ordinal))
                    return "验收项目被更换、调整顺序或遗漏。请按最初 pinned 的 " + outcomes.Count +
                        " 项要求逐项核对并保持 outcomes 不变。";
            }
            if (action.Proofs == null || action.Proofs.Length != outcomes.Count)
                return "请分别核对全部 " + outcomes.Count + " 项要求并提交 proofs 数组（与 outcomes 一一对应，共需 " +
                    outcomes.Count + " 项），不能只给一条笼统证据。";
            for (int i = 0; i < outcomes.Count; i++)
            {
                string proof = (action.Proofs[i] ?? "").Trim();
                if (proof.Length == 0 || String.Equals(proof, outcomes[i], StringComparison.Ordinal))
                    return "缺少可核实结果「" + outcomes[i] + "」的可见证据，请对照当前画面逐项核实。";
            }
            if (action.Proofs.Select(p => (p ?? "").Trim()).Distinct(StringComparer.Ordinal).Count() != outcomes.Count)
                return "多项要求使用了相同的证据，请分别核实每一项的实际可见结果。";
            if (String.IsNullOrWhiteSpace(action.Evidence))
                action.Evidence = String.Join("；", action.Proofs.Select(p => p.Trim()).ToArray());
            return null;
        }
    }
}
