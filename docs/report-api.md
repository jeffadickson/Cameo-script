# `report`

```swift
use report
```

## `Measurement`

Values and inclusive bounds share one unit. Percentages are already in
percent units. Decimals control display only, never comparison precision.

```swift
export record Measurement
```

Runtime binding · line 13

## `Metric`

```swift
export record Metric
```

Runtime binding · line 23

## `Block`

```swift
export union Block
```

Runtime binding · line 48

## `Report`

```swift
export record Report
```

Runtime binding · line 93

## `ReportBuilder`

Append in place for large generated documents. Copy the outer lists at
publication so freezing a Report leaves the builder usable. Blocks own
their nested data from insertion, including each individual table row.

```swift
export mut record ReportBuilder
```

Runtime binding · line 153

## `builder`

```swift
export fn builder(title: string) -> ReportBuilder
```

Runtime binding · line 216

## `report`

Ordinary closures keep the report grammar in this library. The document
snapshot is created only after its callback finishes successfully.

```swift
export fn report(title: string, compose: function(ReportBuilder)) -> Report
```

Runtime binding · line 228

## `section`

Sections store blocks only. Reject document metadata instead of losing it.

```swift
export fn section(parent: ReportBuilder, title: string, compose: function(ReportBuilder), level: integer = 2)
```

Runtime binding · line 235

## `create`

Empty metadata is omitted in presentation formats and encoded as "" in JSON.

```swift
export fn create(title: string, subtitle: string = "", generatedBy: string = "") -> Report
```

Runtime binding · line 245

## `writeText`

```swift
export fn writeText(r: Report, w: Writer)
```

Runtime binding · line 390

## `writeMarkdown`

```swift
export fn writeMarkdown(r: Report, w: Writer)
```

Runtime binding · line 456

## `Theme`

```swift
export enum Theme
```

Type only · line 604

## `writeThemedHtml`

```swift
export fn writeThemedHtml(r: Report, w: Writer, theme: Theme)
```

Runtime binding · line 621

## `writeHtml`

```swift
export fn writeHtml(r: Report, w: Writer)
```

Runtime binding · line 664

## `themedHtml`

```swift
export fn themedHtml(r: Report, theme: Theme) -> string
```

Runtime binding · line 668

## `writeJson`

```swift
export fn writeJson(r: Report, w: Writer)
```

Runtime binding · line 710

## `renderText`

```swift
export fn renderText(r: Report) -> string
```

Runtime binding · line 741

## `renderMarkdown`

```swift
export fn renderMarkdown(r: Report) -> string
```

Runtime binding · line 747

## `renderHtml`

```swift
export fn renderHtml(r: Report) -> string
```

Runtime binding · line 753

## `renderJson`

```swift
export fn renderJson(r: Report) -> string
```

Runtime binding · line 759

## `compare`

```swift
export fn compare(current: Report, baseline: Report) -> Report
```

Runtime binding · line 801

## `readBaseline`

```swift
export fn readBaseline(text: string) -> Report
```

Runtime binding · line 836
