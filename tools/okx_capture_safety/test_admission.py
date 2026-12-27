from dataclasses import replace
import unittest
import admission as a

F = a.RESERVE + a.CAP + a.BUFFER
E = a.Event
TRACE = [E(0,"connect",F), E(1,"subscribe",F),
         *(E(2,"ack",F,c,s) for c,s in sorted(a.ACKS)),
         E(3,"record",F,"books",a.SYMBOL,100),
         E(a.END,"close",F-100,size=50,lost=0)]


def check(trace=TRACE, ip=2, growth=0):
    return a.simulate(trace, competing=ip, growth=growth)


class Admission(unittest.TestCase):
    def test_exact_boundaries(self):
        self.assertEqual(F, 5503975424)
        self.assertEqual(check(), "smoke-only")
        self.assertEqual(check(TRACE[:-1]+[replace(TRACE[-1],size=a.CAP-100)]),"smoke-only")

    def test_ip(self):
        for value in [None, -1, 3, True]:
            self.assertEqual(check(ip=value),"ip-budget")

    def test_growth(self):
        self.assertEqual(check(growth=None),"growth-unknown")
        self.assertEqual(check(growth=a.BUFFER+1),"disk")

    def test_free(self):
        for i in [0, -1]:
            t = TRACE.copy()
            t[i] = replace(t[i], free=t[i].free-1)
            self.assertEqual(check(t),"disk")

    def test_quota(self):
        self.assertEqual(check(TRACE[:-1]+[replace(TRACE[-1],size=a.CAP-99)]),"quota")

    def test_retries_and_gaps(self):
        for kind in ["connect","subscribe","reconnect","gap","server-error","unknown"]:
            self.assertEqual(check(TRACE[:-1]+[E(4,kind,F)]+TRACE[-1:]),"unexpected-event")

    def test_acks(self):
        for i in range(2,6):
            self.assertNotEqual(check(TRACE[:i]+TRACE[i+1:]),"smoke-only")
            for ack in [TRACE[i],replace(TRACE[i],scope="bad")]:
                self.assertEqual(check(TRACE[:i+1]+[ack]+TRACE[i+1:]),"bad-ack")

    def test_loss(self):
        for lost in [None, 1, False]:
            self.assertEqual(check(TRACE[:-1]+[replace(TRACE[-1],lost=lost)]),"loss")

    def test_elapsed(self):
        for ms in [2,a.END-1,a.END+1]:
            self.assertNotEqual(check(TRACE[:-1]+[replace(TRACE[-1],ms=ms)]),"smoke-only")
        self.assertEqual(check(TRACE[:-1]),"incomplete")
        self.assertEqual(check(TRACE+TRACE),"after-close")

    def test_records(self):
        self.assertEqual(check(TRACE[:-2]+[replace(TRACE[-1],free=F)]),"incomplete")
        for r in [replace(TRACE[-2],scope="bad"),replace(TRACE[-2],ms=a.END)]:
            self.assertNotEqual(check(TRACE[:-2]+[r]+TRACE[-1:]),"smoke-only")

