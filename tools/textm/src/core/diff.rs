//! 行级差异：与文件比较的统一 diff。

/// 生成统一 diff 文本（用于「与文件比较」视图）。
pub fn unified_diff(
    old: &[String],
    new: &[String],
    old_name: &str,
    new_name: &str,
    context: usize,
) -> String {
    let mut out = String::new();
    out.push_str(&format!("--- {old_name}\n+++ {new_name}\n"));
    let n = old.len();
    let m = new.len();
    if n.saturating_mul(m) > 16_000_000 {
        out.push_str("@@ 文件过大，仅显示行数变化 @@\n");
        out.push_str(&format!("- {n} 行\n+ {m} 行\n"));
        return out;
    }
    // 逐行动态规划求编辑脚本（LCS 回溯）
    let stride = m + 1;
    let mut table = vec![0u32; (n + 1) * stride];
    for i in (0..n).rev() {
        for j in (0..m).rev() {
            table[i * stride + j] = if old[i] == new[j] {
                table[(i + 1) * stride + j + 1] + 1
            } else {
                table[(i + 1) * stride + j].max(table[i * stride + j + 1])
            };
        }
    }
    let mut script: Vec<(char, usize, usize)> = Vec::new(); // (' ', old, new) / ('-', old) / ('+', new)
    let (mut i, mut j) = (0usize, 0usize);
    while i < n && j < m {
        if old[i] == new[j] {
            script.push((' ', i, j));
            i += 1;
            j += 1;
        } else if table[(i + 1) * stride + j] >= table[i * stride + j + 1] {
            script.push(('-', i, 0));
            i += 1;
        } else {
            script.push(('+', 0, j));
            j += 1;
        }
    }
    while i < n {
        script.push(('-', i, 0));
        i += 1;
    }
    while j < m {
        script.push(('+', 0, j));
        j += 1;
    }

    // 提取带上下文的块：把间隔不超过 2*context 的改动合并成一个 hunk。
    let changes: Vec<usize> = script
        .iter()
        .enumerate()
        .filter(|(_, e)| e.0 != ' ')
        .map(|(i, _)| i)
        .collect();
    let mut cursor = 0usize;
    while cursor < changes.len() {
        let first = changes[cursor];
        let mut last = first;
        let mut probe = cursor + 1;
        while probe < changes.len() && changes[probe] <= last + 2 * context + 1 {
            last = changes[probe];
            probe += 1;
        }
        cursor = probe;
        let start = first.saturating_sub(context);
        let end = (last + context + 1).min(script.len());
        let mut old_start = 0usize;
        let mut new_start = 0usize;
        for entry in &script[..start] {
            match entry.0 {
                ' ' => {
                    old_start += 1;
                    new_start += 1;
                }
                '-' => old_start += 1,
                '+' => new_start += 1,
                _ => {}
            }
        }
        let old_count = script[start..end].iter().filter(|e| e.0 != '+').count();
        let new_count = script[start..end].iter().filter(|e| e.0 != '-').count();
        out.push_str(&format!(
            "@@ -{},{} +{},{} @@\n",
            old_start + 1,
            old_count,
            new_start + 1,
            new_count
        ));
        for entry in &script[start..end] {
            match entry.0 {
                ' ' => out.push_str(&format!(" {}\n", old[entry.1])),
                '-' => out.push_str(&format!("-{}\n", old[entry.1])),
                '+' => out.push_str(&format!("+{}\n", new[entry.2])),
                _ => {}
            }
        }
    }
    if out.lines().count() <= 2 {
        out.push_str("(没有差异)\n");
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn lines(text: &str) -> Vec<String> {
        text.split('\n').map(|s| s.to_string()).collect()
    }

    #[test]
    fn unified_diff_has_hunks() {
        let old = lines("one\ntwo\nthree");
        let new = lines("one\n2\nthree\nfour");
        let text = unified_diff(&old, &new, "a", "b", 1);
        assert!(text.contains("@@"));
        assert!(text.contains("-two"));
        assert!(text.contains("+2"));
        assert!(text.contains("+four"));
    }
}
