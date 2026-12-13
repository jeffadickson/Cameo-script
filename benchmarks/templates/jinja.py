"""Native Jinja driver for the cross-runtime fixture."""
import time
import jinja2

model = {"rows": ["reg_" + str(i) for i in range(512)]}
expected = "".join(row + "=0;\n" for row in model["rows"])
render = jinja2.Template("{% for row in rows %}{{ row }}=0;\n{% endfor %}").render
times = []
for sample in range(-2, 9):
    start = time.perf_counter_ns()
    for _ in range(20):
        if render(model) != expected:
            raise ValueError("output mismatch")
    if sample >= 0:
        times.append((time.perf_counter_ns() - start) / 20000)
times.sort()
print(jinja2.__version__, times[4], times[0], times[8])
