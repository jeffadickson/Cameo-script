-- The module `log`: `import { log } from "log"`. Not a global: programs keep the name for themselves.
global record __LogFunctions
    trace: function(string, ? {string:any})
    debug: function(string, ? {string:any})
    info: function(string, ? {string:any})
    warn: function(string, ? {string:any})
    error: function(string, ? {string:any})
end
global record __log
    log: __LogFunctions
end
