-- Cameo.Formal specification prelude (built on CAMEO-HL-001..005).
--
-- Standard declaration attributes recognized by formal verification backends
-- (VeloFormal / vf-cameo, SymbiYosys bridges, and static contract analyzers):
--   @formal                         Marks a declaration as part of a formal specification.
--   @contract(module = "...", ...)  Binds a formal contract function/record to an RTL module.
--   @invariant(label?)              Declares a safety invariant that must hold on every cycle.
--   @require(label?)                Declares a precondition / environment assumption.
--   @ensure(label?)                 Declares a postcondition / proof obligation.
--   @cover(label?)                  Declares a reachability cover property.
--   @lemma(label?)                  Declares an auxiliary inductive lemma.
--
-- Temporal and quantifier primitives below are declaration-only type signatures
-- for static checking (`cameo check`) and canonical JSON AST export (`cameo ast`).

global prev: function<T>(T, ? integer): T
global past: function<T>(T, ? integer): T
global initstate: function(): boolean
global rose: function(boolean | integer | BitVec): boolean
global fell: function(boolean | integer | BitVec): boolean
global stable: function<T>(T): boolean
global changed: function<T>(T): boolean
global forall: function<T>(function(T): boolean): boolean
global exists: function<T>(function(T): boolean): boolean
global assume: function(boolean, ? string)
global cover: function(boolean, ? string)
global assert_prop: function(boolean, ? string)
global implies: function(boolean, boolean): boolean
global iff: function(boolean, boolean): boolean

global record formal
   prev: function<T>(T, ? integer): T
   past: function<T>(T, ? integer): T
   initstate: function(): boolean
   rose: function(boolean | integer | BitVec): boolean
   fell: function(boolean | integer | BitVec): boolean
   stable: function<T>(T): boolean
   changed: function<T>(T): boolean
   forall: function<T>(function(T): boolean): boolean
   exists: function<T>(function(T): boolean): boolean
   assume: function(boolean, ? string)
   cover: function(boolean, ? string)
   assert_prop: function(boolean, ? string)
   implies: function(boolean, boolean): boolean
   iff: function(boolean, boolean): boolean
end
