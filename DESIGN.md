---
name: VoiceDock
description: タスクトレイに常駐する音声入力ツールの、静かな道具箱のようなダークテーマ
colors:
  night-bg: "#1b1b1f"
  panel: "#232328"
  control: "#2b2b31"
  control-hover: "#37373e"
  control-pressed: "#44444c"
  hairline: "#3c3c44"
  control-border: "#74747f"
  paper-text: "#e8e8ea"
  sub-text: "#a9a9b2"
  disabled-text: "#7c7c86"
  guide-blue: "#6aa5ff"
  action-blue: "#2f6fe0"
  action-blue-hover: "#3d7df0"
  action-blue-pressed: "#2660c8"
  selection-navy: "#2a3550"
  recording-red: "#e5484d"
  danger-red: "#f0686c"
  caution-amber: "#e5a33b"
  ready-green: "#4cc38a"
typography:
  title:
    fontFamily: "Yu Gothic UI, Yu Gothic, Meiryo UI, sans-serif"
    fontSize: "20px"
    fontWeight: 600
  section:
    fontFamily: "Yu Gothic UI, Yu Gothic, Meiryo UI, sans-serif"
    fontSize: "14px"
    fontWeight: 600
  body:
    fontFamily: "Yu Gothic UI, Yu Gothic, Meiryo UI, sans-serif"
    fontSize: "13px"
    fontWeight: 400
  note:
    fontFamily: "Yu Gothic UI, Yu Gothic, Meiryo UI, sans-serif"
    fontSize: "12px"
    fontWeight: 400
    lineHeight: "18px"
rounded:
  control: "4px"
  panel: "6px"
  toast: "8px"
  overlay: "26px"
spacing:
  xs: "4px"
  sm: "6px"
  md: "12px"
  lg: "18px"
  window: "24px"
components:
  button:
    backgroundColor: "{colors.control}"
    textColor: "{colors.paper-text}"
    rounded: "{rounded.control}"
    padding: "5px 14px"
    height: "30px"
  button-hover:
    backgroundColor: "{colors.control-hover}"
  button-pressed:
    backgroundColor: "{colors.control-pressed}"
  button-primary:
    backgroundColor: "{colors.action-blue}"
    textColor: "#ffffff"
    rounded: "{rounded.control}"
  button-primary-hover:
    backgroundColor: "{colors.action-blue-hover}"
  button-primary-pressed:
    backgroundColor: "{colors.action-blue-pressed}"
  button-danger:
    backgroundColor: "{colors.control}"
    textColor: "{colors.danger-red}"
    rounded: "{rounded.control}"
  input:
    backgroundColor: "{colors.control}"
    textColor: "{colors.paper-text}"
    rounded: "{rounded.control}"
    padding: "5px 7px"
    height: "30px"
  panel:
    backgroundColor: "{colors.panel}"
    rounded: "{rounded.panel}"
    padding: "14px 16px"
---

# Design System: VoiceDock

## Overview

**Creative North Star: 「静かな道具箱」**

ふだんは目立たず、開いたときは必要なものがすぐ見つかる。VoiceDock は別のアプリで作業している最中に使うため、画面は主張せず、状態と次の操作だけをはっきり示す。装飾は少なくし、色は意味があるところにだけ使う。派手な色や動きは使わない。

対象は Windows の WPF アプリで、テーマはダーク固定。値の正本は `src/VoiceDock/UI/Theme.xaml`。

**Key Characteristics:**
- 3 段の暗い面（背景・パネル・部品）で構造を示し、影は使わない
- 青は操作の目印、赤は録音中と危険、橙は注意、緑は準備完了
- 1 画面に題名は 1 つ、主なボタンは 1 つ
- 説明は 1 行。続きは開いたときだけ出す

## Colors

低い彩度の暗い灰色を土台に、役割を持つ少数の色だけを置く。

### Primary
- **Guide Blue** (guide-blue): キーボードのフォーカス枠、選択中のタブの下線、入力中の輪郭、文字だけのボタン。
- **Action Blue** (action-blue): 主なボタン、オンのチェックボックス、進み具合の塗り。

### Secondary
- **Recording Red** (recording-red): 録音中のオーバーレイとトレイアイコンだけ。
- **Danger Red** (danger-red): 消す・初期化するボタンの文字と、エラー。
- **Caution Amber** (caution-amber): 注意の文。
- **Ready Green** (ready-green): 「話せます」などの準備完了。

### Neutral
- **Night / Panel / Control**: 面の 3 段。下から順に背景、まとまり、押せる部品。
- **Hairline**: 区切り線とパネルの枠。**Control Border**: 押せる・入力できる部品の輪郭（背景に対して 3:1 以上）。
- **Paper Text / Sub Text / Disabled Text**: 本文、補足、押せない文字。

### Named Rules

**The Red Means Listening Rule.** 録音中の赤は、録音していることだけを表す。操作の目印や飾りに使わない。

**The Inherited Text Rule.** 全体の TextBlock には文字色を指定しない。ボタンやタブの中で、押せない色や危険の色が受け継がれるようにする。

## Typography

**Body Font:** Yu Gothic UI（予備: Yu Gothic、Meiryo UI）

日本語の Windows 標準の書体 1 つだけを使い、大きさと太さで階層を作る。

### Hierarchy
- **Title** (600, 20px): 画面の題名。
- **Section** (600, 14px): 画面内の区切りの見出し。
- **Body** (400, 13px): 項目名、ボタン、本文。
- **Note** (400, 12px, 行の高さ 18px): 補足、注意、表の見出し。

Windows の「テキストのサイズ」の倍率は、画面の中身の拡大で反映する。

## Layout

画面の余白は左右 24px・上 20px。項目は「名前 → 部品 → 1 行の説明」の順に縦に並べ、名前と部品の間は 6px、項目の間は 12〜16px、節の間は区切り線と上下 18px。チェックボックスの説明は、箱の幅にそろえて 27px 字下げする。

項目の多い画面はタブで分ける。全体の状態は、タブの外に置いて常に見えるようにする。画面は位置と大きさを覚える。

## Elevation & Depth

影は使わない。階層は面の明るさの差と 1px の線で示す。ツールチップ、メニュー、通知も影を持たず、輪郭で背景と分ける。浮いて出る表示（オーバーレイ、通知）だけは、半透明の暗い面を使う。

## Shapes

部品の角は 4px、まとまりの枠とフォーカス枠は 6px、通知は 8px。録音中のオーバーレイだけは両端が丸いカプセル形（480×52px、角 26px）で、ほかの画面と区別する。

## Components

### Buttons
控えめな面に 1px の輪郭。高さ 30px 以上、内側の余白 5px 14px。
- **通常**: Control の面。ホバーと押下で 1 段ずつ明るくなる。
- **主なボタン**: Action Blue の塗りと白い太字。1 画面に 1 つ。
- **危険なボタン**: 通常の面に Danger Red の文字。ホバーで赤みの面。
- **文字だけのボタン**: Guide Blue の文字。ホバーで下線。
- **押せない**: 半透明にせず、Panel の面と Disabled Text にする。

### Inputs / Selects
Control の面、Control Border、角 4px。ホバーで輪郭が Sub Text、入力中は Guide Blue。コンボボックスは、閉じている間はマウスホイールで値が変わらない。

### Checkbox
18px の箱。オンは Action Blue の塗りに白い印。長い説明は折り返す。

### Tabs
横並び。選択中は Panel の面、太字、Guide Blue の 2px の下線。

### Disclosure（詳しく）
矢印と Guide Blue の 12px の文字。何が開くかが分かる名前を付ける。

### Dialog
ボタンには「削除する」「置き換える」のように、押すと起きることを書く。取り消せない操作では、Enter の既定をキャンセルにする。

### Toast
右下に出る半透明の面。種類は左の細い帯の色（青・橙・赤）で示す。エラーは自動で消さない。

### Recording Overlay（この製品の目印）
赤いマイク、音量で動く 36 本の波形、認識途中の文字。クリックは透過し、入力先のフォーカスを奪わない。出現と消失は 160〜200ms のフェードだけ。文章が入力待ちの間は、止めた後も「入力欄をクリックすると入力します（2 件）」を残す。話している間は認識途中の文字を優先する。

## Do's and Don'ts

### Do:
- **Do** 色は `Theme.xaml` の名前で参照し、各画面に直接書かない。
- **Do** 状態は文字でも示し、色だけに頼らない。
- **Do** キーボードの位置を、共通のフォーカス枠（Guide Blue 2px）で示す。
- **Do** 効かない項目は選べなくし、理由を近くに出す。

### Don't:
- **Don't** 派手な色、グラデーション、光る効果、大きな動きを使う。
- **Don't** 録音中の赤を、操作の目印や飾りに使う。
- **Don't** 入力先のアプリからフォーカスを奪う表示を出す。
- **Don't** 1 画面に主なボタンを 2 つ以上置く。
