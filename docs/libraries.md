# Cameo libraries

Choose one of these equivalent ways to refer to a module or its exports.

```swift
use engineering.waveform
use engineering.waveform as wf
use engineering.waveform { rms, frequency as hz }
```

The first form binds `waveform`. The second binds `wf`. The third binds only
`rms` and `hz`. Omit the file extension. Existing `import wf from "engineering.waveform"`
works unchanged. Both forms share the same checker and module cache.
