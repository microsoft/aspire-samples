package com.microsoft.aspire.samples.petclinic;

import static org.hamcrest.Matchers.empty;
import static org.hamcrest.Matchers.greaterThan;
import static org.hamcrest.Matchers.greaterThanOrEqualTo;
import static org.hamcrest.Matchers.not;
import static org.mockito.ArgumentMatchers.any;
import static org.mockito.ArgumentMatchers.anyLong;
import static org.mockito.Mockito.doAnswer;
import static org.springframework.test.web.servlet.request.MockMvcRequestBuilders.get;
import static org.springframework.test.web.servlet.request.MockMvcRequestBuilders.post;
import static org.springframework.test.web.servlet.result.MockMvcResultMatchers.content;
import static org.springframework.test.web.servlet.result.MockMvcResultMatchers.jsonPath;
import static org.springframework.test.web.servlet.result.MockMvcResultMatchers.status;

import java.time.LocalDate;
import java.util.concurrent.atomic.AtomicInteger;

import org.junit.jupiter.api.Test;
import org.springframework.beans.factory.annotation.Autowired;
import org.springframework.boot.test.context.SpringBootTest;
import org.springframework.boot.webmvc.test.autoconfigure.AutoConfigureMockMvc;
import org.springframework.test.context.ActiveProfiles;
import org.springframework.test.context.bean.override.mockito.MockitoSpyBean;
import org.springframework.test.web.servlet.MockMvc;

@SpringBootTest(properties = {
	"petclinic.demo.enabled=true",
	"spring.datasource.url=jdbc:h2:mem:petclinic-demo"
})
@AutoConfigureMockMvc
@ActiveProfiles("test")
class DemoEndpointsTests {

	@Autowired
	private MockMvc mvc;

	@MockitoSpyBean
	private VisitScheduler scheduler;

	@Test
	void simulatedTrafficBooksVisitsAndHitsTheExpectedProblems() throws Exception {
		mvc.perform(post("/demo/simulate"))
			.andExpect(status().isOk())
			.andExpect(jsonPath("$.visitsBooked", greaterThan(0)))
			.andExpect(jsonPath("$.slotConflicts", greaterThanOrEqualTo(1)))
			.andExpect(jsonPath("$.invalidRequests").value(1));

		mvc.perform(post("/demo/seed"))
			.andExpect(status().isOk())
			.andExpect(jsonPath("$.booked", greaterThanOrEqualTo(21)));
	}

	@Test
	void aSeedThatFailsPartwayKeepsTheCurrentSchedule() throws Exception {
		var schedule = get("/api/visits").param("from", LocalDate.now().toString()).param("days", "5");
		var before = mvc.perform(schedule)
			.andExpect(jsonPath("$", not(empty())))
			.andReturn().getResponse().getContentAsString();

		var bookings = new AtomicInteger();
		doAnswer(invocation -> {
			if (bookings.incrementAndGet() == 5) {
				throw new IllegalStateException("Simulated database failure");
			}
			return invocation.callRealMethod();
		}).when(scheduler).book(anyLong(), anyLong(), any());

		mvc.perform(post("/demo/seed"))
			.andExpect(status().isInternalServerError());

		mvc.perform(schedule)
			.andExpect(content().string(before));
	}
}
